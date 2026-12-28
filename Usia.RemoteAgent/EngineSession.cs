using System.Diagnostics;
using System.Threading.Channels;
using Usia.Shared;

namespace Usia.RemoteAgent;

/// <summary>
/// 1 sessionId ↔ 1 エンジン子プロセス ↔ 1 SecureSession(Responder)。spec.md v4.3.5 §6 step2 / §9.1 / §9.3 / §10 / §14。
///
/// ・**純パススルー(v4.3.5)**:エージェントは `usi`/`isready` を自発送信しない。プロセスを起動し生存を HS ok で
///   返すだけで、以降は GUI のコマンドを stdin へ、エンジンの stdout を GUI へそのまま中継する。
///   (v4.3.4 までは内部 probe を送っていたが、`usi` にプロセスあたり一度しか応答しないエンジン(tiger)で
///    唯一の応答をエージェントが使い切り、GUI が id/option を取れない／flush で二重配送になる問題の一因。§14)
/// ・Established 前に出た出力は保険で buffer し Established 時に RELIABLE flush(仕様準拠エンジンは `usi` まで無出力。
///   非準拠エンジンの前置きprint対策に過ぎない)
/// ・エンジン→GUI は**内容変換ゼロ**:stdout をそのまま転送する。重複ブロックは GUI が `usi` を複数回送ったときだけ、
///   応答も 1:1 で増える = direct-launch と同一挙動。状態付きの exactly-once フィルタは一時導入したが、
///   ブロック途中(`option`/`usiok`)まで殺す退歩を起こしたため撤去した(透明性優先。§14 v4.3.5)
/// ・「エンジンが USI を話さない/応答しない」は HS では弾かず、wdog が確立後に理由付きで閉じる
///   (ENGINE_NO_USIOK / ENGINE_NO_READYOK。§14 v4.3.5)
/// ・parking(§9.3): peer 不在でもエンジンは kill しない。peer なしの探索が searchWithoutPeerSec を超えたときだけ退避
/// ・エンジン異常終了(§10): コメント行 + CH_CLOSE{ENGINE_DIED} で明示的に終わる。復活は試みない
/// </summary>
public sealed class EngineSession
{
    public SecureSession Session { get; }
    public string SessionHex { get; }

    private readonly RemoteAgentConfig _cfg;
    private readonly AgentLog _log;
    private readonly object _lock = new();

    private Process? _proc;
    private StreamWriter? _toEngine;
    // エンジン stdin への書き込みは単一ポンプに一元化する(2026-12-28 実測バグ修正・§14)。
    // fire-and-forget で WriteAsync を多重起動すると StreamWriter はスレッドセーフでなく、
    // burst(確立時 flush、将棋所の setoption×N→position→go)で行が黙って消えた。
    // 現場症状: go がエンジンに届かず「engine lines since go = 0」/ e2e で FakeEngine に seq が飛ぶ。
    private readonly Channel<string> _engineIn = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly List<string> _bootLines = [];   // Established までの stdout(保険)。flush 済みなら空
    private bool _bootFlushed;
    private bool _closing;                            // Destroy/エンジン死亡/wdog で既にクローズ手続きに入った
    private readonly List<string> _stderrPeek = [];   // 診断用だけに保持(§14 の読み捨て自体は変わらない)
    private const int MaxPeekLines = 12;              // ダンプ上限。ログ氾濫防止

    // parking 状態(§9.3)
    public bool PeerPresent { get; private set; } = true;
    public long LastPeerActiveMs { get; private set; } = NowMs;   // LRU は「最も古い切断中」から選ぶ
    private long _engineBusySinceMs = -1;             // go を送って bestmove 未着の間だけ >=0
    private long _engineLinesSinceGo;                 // 同上の間に受けたエンジン stdout 行数(探索心拍の診断)
    private int _searchTick;                          // SearchingTick の間引き用カウンタ

    // プロトコル wdog(§14 v4.3.5)。純パススルーでは「エンジンの健全性」は HS ではなく確立後の初回往復で測る
    private long _awaitingUsiAnswerSinceMs = -1;      // GUI の `usi` を転送後 >=0。ハンドシェイク出力受診で解除
    private long _awaitingReadyOkSinceMs = -1;        // GUI の `isready` を転送後 >=0。readyok 受診で解除
    private const int EngineAnswerTimeoutSec = 12;    // 旧内部 probe 時代と同じ上限。将棋所側のタイムアウトより短く理由を先に出す

    private static long NowMs => Environment.TickCount64;
    private string SidShort => SessionHex[..Math.Min(8, SessionHex.Length)];

    public EngineSession(SecureSession session, string sessionHex, RemoteAgentConfig cfg, AgentLog log)
    {
        Session = session;
        SessionHex = sessionHex;
        _cfg = cfg;
        _log = log;

        session.Established += OnEstablished;
        session.LineReceived += OnGuiLine;         // GUI→エンジン: そのまま stdin へ
        session.ClosedByPeer += TerminateFromPeer; // peer の CH_CLOSE / ローカル失敗 → 片付け(idempotent)
    }

    // ================= ハンドシェイク(§6 step2 v4.3.5: プロセス起動のみ) =================

    /// <summary>HS_INIT 受信後に呼ばれる。エンジンプロセスを起動し、生存を確認できたら即 RespondHandshake(ok)。
    /// **usi/isready は送らない**——USI プロトコルは確立後、GUI の最初のコマンドから始まる(v4.3.5)。</summary>
    public async Task StartEngineAsync(CancellationToken ct)
    {
        var engineId = Session.EngineRequested ?? "";
        var entry = _cfg.FindEngine(engineId) ?? (_cfg.DefaultEngine is null ? null : _cfg.FindEngine(_cfg.DefaultEngine));
        if (entry is null)
        {
            RespondSafe(false, "UNKNOWN_ENGINE");
            return;
        }

        Process proc;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = entry.Path,
                WorkingDirectory = Path.GetDirectoryName(entry.Path) ?? ".",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,   // §14: stderr は必ず読む(溜まるとデッドロック)。内容は捨てて行数のみ
                UseShellExecute = false,
                CreateNoWindow = true,
                // §14 UTF-8 明示。既定の CP932 で日本語棋士名・定数評価が化けるのを防ぐ(Linux ではそのまま UTF-8)
                StandardInputEncoding = AgentLog.Utf8NoBom,
                StandardOutputEncoding = AgentLog.Utf8NoBom,
                StandardErrorEncoding = AgentLog.Utf8NoBom,
            };
            proc = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start returned null");
            // 診断: 子プロセスに実際に設定された cwd を必ずログに残す(評価関数等の相対パス解決の検証材料)
            _log.Info($"session={SidShort} engine started pid={proc.Id} exe=\"{entry.Path}\" cwd=\"{psi.WorkingDirectory}\"");
        }
        catch (Exception e)
        {
            _log.Err($"session={SidShort} engine start failed: {e.Message}");
            RespondSafe(false, "ENGINE_START_FAILED");
            return;
        }

        lock (_lock) { _proc = proc; }
        _toEngine = proc.StandardInput;
        _toEngine.NewLine = "\n"; // §14: 行終端は LF に正規化(受信側も LF で再結合する)
        _ = EngineStdinPumpAsync(); // 唯一の書き手。_toEngine 代入後に起動するので w は常に有効

        proc.Exited += (_, _) => OnEngineDied();
        proc.ErrorDataReceived += (_, e) => PeekStderr(e.Data);  // §14: 捨て読み(デッドロック防止)は維持し、診断用に先頭数行だけ上限保持
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) OnEngineLine(e.Data); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        // 早期死にチェック: spawn は出来ても DLL 欠落等で即終了する場合は HS_RESP 前に拒否したい。
        // 「起動したが USI を話さない」は HS では弾かない(v4.3.5)——GUI の usi 往復を WatchdogTick が待って理由を出す
        await Task.Delay(400, CancellationToken.None).ConfigureAwait(false);
        bool dead; try { dead = proc.HasExited; } catch { dead = true; }
        if (dead || ct.IsCancellationRequested)
        {
            DumpEngineDiagnostics("engine exited right after spawn");
            RespondSafe(false, "ENGINE_START_FAILED");
            Destroy("engine exited right after start");   // idempotent。Exited イベントが既に走っていれば no-op
            return;
        }

        _log.Info($"session={SidShort} engine alive (pid={proc.Id}), responding HS ok — protocol starts from GUI's first command");
        RespondSafe(true, null);
    }

    // ================= 診断出力(起動失敗・wdog・エンジン死亡共通) =================

    private void PeekStderr(string? line)
    {
        if (line is null) return;
        lock (_lock)
        {
            if (_stderrPeek.Count < MaxPeekLines) _stderrPeek.Add(line);   // 上限に達したら以降は本当に捨て読み
        }
    }

    /// <summary>エンジン無応答/異常終了の切り分け用。捕捉中の stdout(buffer 分)+ stderr プレビューを warn でダンプする。
    /// エンジンの出力自体は平文で機密でない(agent 自身のローカルログ)。定数評価中の大量出力に備え行数・長さとも上限。</summary>
    private void DumpEngineDiagnostics(string stage)
    {
        List<string> stdout, stderr;
        lock (_lock)
        {
            stdout = [.. _bootLines];
            stderr = [.. _stderrPeek];
        }
        _log.Warn($"session={SidShort} engine diagnosis ({stage}): stdout={stdout.Count} line(s), stderr(preview)={stderr.Count} line(s)");
        foreach (var l in stdout.Take(MaxPeekLines)) _log.Warn($"session={SidShort}   engine| {Trunc(l)}");
        foreach (var l in stderr) _log.Warn($"session={SidShort}   engine! {Trunc(l)}");

        static string Trunc(string s) => s.Length <= 200 ? s : s[..200] + "…(truncated)";
    }

    /// <summary>キャパ超過(NO_CAPACITY 等)でエンジンを起動せずに拒否する(§6 v4.3: 拒否は平文 HS_RESP)。</summary>
    public void RejectHandshake(string reason) => RespondSafe(false, reason);

    private void RespondSafe(bool ok, string? err)
    {
        try { Session.RespondHandshake(ok, err); }
        catch (Exception e) { _log.Warn($"session={SidShort} respond handshake skipped: {e.GetType().Name}: {e.Message}"); }
    }

    // ================= エンジン stdout → GUI (§9.1 分類 + v4.3.5 exactly-once) =================

    private void OnEngineLine(string line)
    {
        var token = FirstToken(line);
        bool handshakeOut = StreamClassifier.IsEngineHandshakeOutput(line);

        string? toSend;
        lock (_lock)
        {
            // 診断カウンタ: go〜bestmove 間にエンジンが出した stdout 行数(探索心拍。Program.Sweep → SearchingTick)
            if (_engineBusySinceMs >= 0) _engineLinesSinceGo++;
            if (token.Equals("bestmove", StringComparison.OrdinalIgnoreCase)) _engineBusySinceMs = -1;

            // wdog 解除: GUI の usi / isready に対してエンジンが応答した(§14 v4.3.5)
            if (_awaitingUsiAnswerSinceMs >= 0 && handshakeOut) _awaitingUsiAnswerSinceMs = -1;
            if (_awaitingReadyOkSinceMs >= 0 && StreamClassifier.IsEngineReadyOk(line)) _awaitingReadyOkSinceMs = -1;

            // Established 前の出力は保険で buffer。確立時に OnEstablished が RELIABLE flush(通常は 0 行)
            if (!_bootFlushed && !Session.IsEstablished)
            {
                _bootLines.Add(line);
                toSend = null;
            }
            else toSend = line;   // 内容変換ゼロ: ライブ転送のみ。重複応答すら GUI の usi 送信と 1:1 で direct-launch と同じ(§14 v4.3.5)
        }

        // ロックを手放してから送る(SecureSession のロックと交差してデッドロックしないため。順序は上で保証済み)
        if (toSend is not null) Session.SendLine(toSend, StreamClassifier.ClassifyEngineLine(line));
    }

    private void OnEstablished()
    {
        List<string> pending;
        lock (_lock)
        {
            pending = [.. _bootLines];
            _bootLines.Clear();
            _bootFlushed = true;             // 以降、エンジン stdout はライブ転送へ
        }

        // v4.3.5: エージェントは usi/isready を自送しないので、仕様準拠エンジンならここは 0 行。
        // 非ゼロは non-spec な前置き print——失わないよう RELIABLE で先頭に配送するだけ(内容変換はしない)
        foreach (var line in pending) Session.SendLine(line, StreamKind.Reliable);

        _log.Info($"session={SidShort} established ({pending.Count} boot lines flushed reliable)");
    }

    // ================= GUI stdin → エンジン =================

    private void OnGuiLine(string line)
    {
        var token = FirstToken(line);
        lock (_lock)
        {
            LastPeerActiveMs = NowMs;   // 何を食わせても peer の活動証拠
            if (token.Equals("go", StringComparison.OrdinalIgnoreCase)) { _engineBusySinceMs = NowMs; _engineLinesSinceGo = 0; }
            else if (token.Equals("usi", StringComparison.OrdinalIgnoreCase))
                _awaitingUsiAnswerSinceMs = NowMs;   // GUI の usi がプロトコルの起点。応答がなければ wdog が理由付きで閉じる(§14)
            else if (token.Equals("isready", StringComparison.OrdinalIgnoreCase))
                _awaitingReadyOkSinceMs = NowMs;     // isready ごとに再arm(正常エンジンなら毎回 readyok が返る)
        }
        _engineIn.Writer.TryWrite(line); // ポンプに積むだけ。到着順のまま直列で stdin に流れる
    }

    /// <summary>エンジン stdin への唯一の書き手。行ごとに write+flush を不可分で行う(改行を跨がせない)。
    /// 並行 StreamWriter 呼び出しによる行消失を防ぐため、ここ以外から _toEngine に書かないこと(quit も含む)。</summary>
    private async Task EngineStdinPumpAsync()
    {
        var w = _toEngine;
        if (w is null) return;
        try
        {
            await foreach (var line in _engineIn.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    w.Write(line);
                    w.Write('\n');
                    w.Flush();
                }
                catch (IOException) { OnEngineDied(); return; }  // stdin が死んだ = エンジンは終わり(元の WriteToEngineAsync と同じ意味論)
                catch (ObjectDisposedException) { return; }      // 既に片付け済み
            }
        }
        catch (Exception) { /* writer 完了後の後始末。Destroy/QuitEngineGracefully 側が回収する */ }
    }

    // ================= parking / プロトコル wdog (§9.3・§14 v4.3.5) =================

    /// <summary>CTL_CH_OPENED/CLOSED ヒントから呼ぶ(非信頼ヒントだが parking の開始/終了合図には十分)。</summary>
    public void OnPeerHint(bool present)
    {
        if (Session.IsClosed) return;   // 閉じたセッションへの後続ヒントは無視(「parking」の誤ログ防止)
        bool changed;
        lock (_lock)
        {
            changed = PeerPresent != present;
            if (changed) { PeerPresent = present; LastPeerActiveMs = NowMs; }
        }
        if (!changed) return;

        Session.SetPeerPresent(present);
        _log.Info($"session={SidShort} peer {(present ? "returned (CH_OPENED)" : "gone -> parking")}");
    }

    /// <summary>エージェントの定期ループ(5s 周期)から呼ぶ。peer なしの探索が searchWithoutPeerSec を超えたら CPU 保護で退避(§9.3)。</summary>
    public bool ParkingExpired(out string reason)
    {
        lock (_lock)
        {
            if (!PeerPresent && _engineBusySinceMs >= 0 && NowMs - _engineBusySinceMs > _cfg.SearchWithoutPeerSec * 1000L)
            {
                reason = $"search without peer exceeded {_cfg.SearchWithoutPeerSec}s";
                return true;
            }
        }
        reason = "";
        return false;
    }

    /// <summary>探索心拍(現場切り分け用)。Sweep と同一ループ(5s 周期)から呼び、探索中のみ ~15s に 1 回、
    /// 経過秒と go 以降のエンジン stdout 行数をログする。行数が増えているのに GUI に出なければリレー/プロキシ側で
    /// 取りこぼし、0 のままならエンジンが無応答 — で切り分ける。</summary>
    public void SearchingTick()
    {
        long busySec, lines; bool peer;
        lock (_lock)
        {
            if (_engineBusySinceMs < 0) return;
            if (++_searchTick % 3 != 0) return;   // 5s 周期 → ~15s に 1 回(長い探索でもログ氾濫しない)
            busySec = (NowMs - _engineBusySinceMs) / 1000;
            lines = _engineLinesSinceGo;
            peer = PeerPresent;
        }
        _log.Info($"session={SidShort} searching {busySec}s: engine lines since go = {lines} (peer={(peer ? "yes" : "no")})");
    }

    /// <summary>プロトコル wdog(§14 v4.3.5)。Sweep と同一ループから呼ぶ。GUI の usi / isready を転送した後、
    /// EngineAnswerTimeoutSec 以内にエンジンから応答がなければコメント行で GUI に理由を告げ、
    /// ENGINE_NO_USIOK / ENGINE_NO_READYOK でセッションを閉じる(=HS 拒否相当を確立後に行う)。</summary>
    public void WatchdogTick()
    {
        string? why = null; long waitedMs = 0;
        lock (_lock)
        {
            if (_closing || Session.IsClosed) return;
            if (_awaitingUsiAnswerSinceMs >= 0 && NowMs - _awaitingUsiAnswerSinceMs > EngineAnswerTimeoutSec * 1000L)
                why = "ENGINE_NO_USIOK";
            else if (_awaitingReadyOkSinceMs >= 0 && NowMs - _awaitingReadyOkSinceMs > EngineAnswerTimeoutSec * 1000L)
                why = "ENGINE_NO_READYOK";
            if (why is null) return;
            waitedMs = NowMs - (why == "ENGINE_NO_USIOK" ? _awaitingUsiAnswerSinceMs : _awaitingReadyOkSinceMs);
            _closing = true;   // 以後 Destroy/OnEngineDied と競合しない(idempotent ガードに入る)
        }

        var cmd = why == "ENGINE_NO_USIOK" ? "usi" : "isready";
        var stage = $"no engine answer within {waitedMs / 1000}s after GUI's '{cmd}'";
        _log.Err($"session={SidShort} watchdog: {stage} -> {why}");
        DumpEngineDiagnostics(stage);   // buffer 中の stdout + stderr プレビュー(エンジン側の切り分け材料)
        try { Session.SendLine($"# USIAgent: engine did not respond ({why})", StreamKind.Reliable); } catch { /* transport なしは想定内 */ }
        _ = CloseSessionAsync(why);     // quit → kill。GUI は理由を見てから再起動できる(§10 クリーンスタート)
    }

    /// <summary>LRU 退避・parking 上限などエージェント側の判断での終了(§9.3)。reason は CH_CLOSE に載せる。</summary>
    public void Destroy(string why)
    {
        lock (_lock)
        {
            if (_closing) return;
            _closing = true;
        }

        _log.Warn($"session={SidShort} destroying: {why}");
        try { Session.SendLine("# USIAgent: session closed", StreamKind.Reliable); } catch { /* transport なしは想定内 */ }
        _ = CloseSessionAsync("EVICTED");
    }

    // ================= 破棄 (§10 クリーンスタート) =================

    /// <summary>エンジン異常終了(§10)。コメント行で GUI に理由を告げて(CH は best-effort)セッションを捨てる。復活は試みない。</summary>
    private void OnEngineDied()
    {
        lock (_lock)
        {
            if (_closing) return;
            _closing = true;
        }

        _log.Warn($"session={SidShort} engine process exited");
        DumpEngineDiagnostics("engine process exited unexpectedly");
        // §10: USI はコメント行 `#` を無視するため、GUI のログに理由を出す正当なチャネルとして使う
        try { Session.SendLine("# USIAgent: engine died, session closed", StreamKind.Reliable); } catch { /* 想定内 */ }
        _ = CloseSessionAsync("ENGINE_DIED");
    }

    /// <summary>peer の CH_CLOSE など正常系。エンジンへは quit を送ってから回収する。</summary>
    private void TerminateFromPeer(string why)
    {
        lock (_lock)
        {
            if (_closing) return;
            _closing = true;
        }

        _log.Info($"session={SidShort} closed by peer: {why}");
        QuitEngineGracefully();
    }

    private async Task CloseSessionAsync(string chCloseReason)
    {
        try { await Session.CloseAsync(chCloseReason, Wire.CloseCode.Normal).ConfigureAwait(false); } catch { /* 対向なしは想定内 */ }
        QuitEngineGracefully();
    }

    /// <summary>quit → 2s 待って kill。幽霊プロセスを残さない。</summary>
    private void QuitEngineGracefully()
    {
        Process? proc; lock (_lock) proc = _proc;
        if (proc is null) return;

        try
        {
            // quit も同じ単一ポンプ経由で送る(直書きはポンプと競合するため禁止)。
            // TryComplete でこれ以上の受付を止め、ポンプが溜まりを流し切ったら終わる(idempotent)。
            if (!proc.HasExited) _engineIn.Writer.TryWrite("quit");
            _engineIn.Writer.TryComplete();
        }
        catch { /* 死んでいる */ }

        // WaitForExit(2000) がポンプの flush を待つ時間も兼ねる(pipe 書き込みは µs〜ms で済む)
        try
        {
            if (!proc.WaitForExit(2000)) proc.Kill(entireProcessTree: true);
        }
        catch { /* 既に終了済み。これ以上はできない */ }
    }

    public bool IsClosing { get { lock (_lock) return _closing; } }

    private static string FirstToken(string line)
    {
        int i = 0;
        while (i < line.Length && (line[i] == ' ' || line[i] == '\t')) i++;
        int j = i;
        while (j < line.Length && line[j] != ' ' && line[j] != '\t') j++;
        return line[i..j];
    }

    public void Dispose()
    {
        QuitEngineGracefully();
        _ = Session.DisposeAsync();
    }
}
