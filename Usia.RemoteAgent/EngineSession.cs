using System.Diagnostics;
using Usia.Shared;

namespace Usia.RemoteAgent;

/// <summary>
/// 1 sessionId ↔ 1 エンジン子プロセス ↔ 1 SecureSession(Responder)。spec.md v4.3 §6 step2 / §9.3 / §10。
///
/// ・起動: usi → (id/option/usiok を捕捉) → isready → readyok で RespondHandshake(ok)。
///   捕捉したブート出力は readiness 判定と診断専用で **GUI には配送しない**(v4.3.3 §14。二重表示が将棋所を混乱させた)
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
    private readonly List<string> _bootLines = [];   // Established までの stdout。flush 済みなら空
    private bool _bootFlushed;
    private bool _closing;                            // Destroy/エンジン死亡で既にクローズ手続きに入った
    private readonly List<string> _stderrPeek = [];   // ハンドシェイク失敗時の診断用だけに保持(§14 の読み捨て自体は変わらない)
    private const int MaxPeekLines = 12;              // ダンプ上限。ログ氾濫防止

    // parking 状態(§9.3)
    public bool PeerPresent { get; private set; } = true;
    public long LastPeerActiveMs { get; private set; } = NowMs;   // LRU は「最も古い切断中」から選ぶ
    private long _engineBusySinceMs = -1;             // go を送って bestmove 未着の間だけ >=0

    private readonly TaskCompletionSource<bool> _usiOkSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _readyOkSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);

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

    // ================= ハンドシェイク(§6 step2: エンジン起動〜isready) =================

    /// <summary>HS_INIT 受信後に呼ばれる。エンジンを起動し、readyok まで待って RespondHandshake(ok) する。</summary>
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

        proc.Exited += (_, _) => OnEngineDied();
        proc.ErrorDataReceived += (_, e) => PeekStderr(e.Data);  // §14: 捨て読み(デッドロック防止)は維持し、診断用に先頭数行だけ上限保持
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) OnEngineLine(e.Data); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        await WriteToEngineAsync("usi").ConfigureAwait(false);

        // usiok → isready → readyok。全体は handshakeTimeoutMs(15s) の内側(SecureSession 側の期限が同時に走る)
        var done = await Task.WhenAny(_usiOkSeen.Task, Task.Delay(TimeSpan.FromSeconds(12), CancellationToken.None)).ConfigureAwait(false);
        if (done != _usiOkSeen.Task || ct.IsCancellationRequested)
        {
            DumpEngineDiagnostics("no usiok within 12 s");   // 無応答ならエンジン出力をログへ(切り分け材料)
            RespondSafe(false, "ENGINE_NO_USIOK");
            Destroy("engine did not answer usi");
            return;
        }

        await WriteToEngineAsync("isready").ConfigureAwait(false);
        done = await Task.WhenAny(_readyOkSeen.Task, Task.Delay(TimeSpan.FromSeconds(12), CancellationToken.None)).ConfigureAwait(false);
        if (done != _readyOkSeen.Task)
        {
            DumpEngineDiagnostics("no readyok within 12 s");
            RespondSafe(false, "ENGINE_NO_READYOK");
            Destroy("engine did not answer isready");
            return;
        }

        // ここから先で HS の相手は AUTH を送ってくる。readyok までの stdout は Established 時に RELIABLE flush(OnEstablished)
        _log.Info($"session={SidShort} engine ready (usiok+readyok seen), responding HS ok");
        RespondSafe(true, null);
    }

    // ================= ハンドシェイク失敗時の診断出力 =================

    private void PeekStderr(string? line)
    {
        if (line is null) return;
        lock (_lock)
        {
            if (_stderrPeek.Count < MaxPeekLines) _stderrPeek.Add(line);   // 上限に達したら以降は本当に捨て読み
        }
    }

    /// <summary>エンジン無応答/異常終了の切り分け用。捕捉中の stdout(boot lines)+ stderr プレビューを warn でダンプする。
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

    // ================= エンジン stdout → GUI (§9.1 分類) =================

    private void OnEngineLine(string line)
    {
        var token = FirstToken(line);
        // shogidokoro2.stars.ne.jp/usi.html(USI 正式定義)では usi への応答は **usiok**。
        // UCI からの移植エンジンが uciok を返す例があるため両方許容する(行自体は無加工で GUI に転送済み)
        if (token.Equals("usiok", StringComparison.OrdinalIgnoreCase) || token.Equals("uciok", StringComparison.OrdinalIgnoreCase)) _usiOkSeen.TrySetResult(true);
        else if (StreamClassifier.IsEngineReadyOk(line)) _readyOkSeen.TrySetResult(true);

        string? toSend;
        lock (_lock)
        {
            if (token.Equals("bestmove", StringComparison.OrdinalIgnoreCase)) _engineBusySinceMs = -1;

            // ブート期(=確立前)は捕捉するだけ。確立時に破棄し GUI には渡さない(v4.3.3 §14)。
            // GUI に届くのは自分自身が送った usi/isready のライブ応答だけで、直接起動と同一の見え方になる
            if (!_bootFlushed && !Session.IsEstablished)
            {
                _bootLines.Add(line);
                toSend = null;
            }
            else toSend = line;
        }

        // ロックを手放してから送る(SecureSession のロックと交差してデッドロックしないため。順序は上で保証済み)
        if (toSend is not null) Session.SendLine(toSend, StreamClassifier.ClassifyEngineLine(line));
    }

    private void OnEstablished()
    {
        int suppressed;
        lock (_lock)
        {
            suppressed = _bootLines.Count;   // v4.3.3: ブート出力は診断専用。GUI には配送しない(§14)
            _bootLines.Clear();
            _bootFlushed = true;             // 以降、エンジン stdout はライブ転送へ切替
        }

        // リアルな USI エンジンは usi/isready に一度しか応答しない。エージェント内部ハンドシェイクの
        // 応答(id/option/usiok/readyok)をフラッシュすると id/option が二重になり、将棋所の option
        // 解析・日本語翻訳が混乱した(設定画面が再生表示される/対局開始時に <id..usiok が出現)。
        // GUI に届くのは自分自身が送った usi/isready のライブ応答だけ = 直接起動と等価な挙動。
        _log.Info($"session={SidShort} established (boot output suppressed: {suppressed} lines, not forwarded)");
    }

    // ================= GUI stdin → エンジン =================

    private void OnGuiLine(string line)
    {
        var token = FirstToken(line);
        lock (_lock)
        {
            LastPeerActiveMs = NowMs;   // 何を食わせても peer の活動証拠
            if (token.Equals("go", StringComparison.OrdinalIgnoreCase)) _engineBusySinceMs = NowMs;
        }
        _ = WriteToEngineAsync(line);
    }

    private async Task WriteToEngineAsync(string line)
    {
        var w = _toEngine;
        if (w is null) return;
        try
        {
            await w.WriteAsync(line + "\n").ConfigureAwait(false);
            await w.FlushAsync().ConfigureAwait(false);
        }
        catch (IOException) { OnEngineDied(); }   // stdin が死んだ = エンジンは終わり
        catch (ObjectDisposedException) { /* 既に片付け済み */ }
    }

    // ================= parking / 死活 (§9.3) =================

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
            var w = _toEngine;
            if (!proc.HasExited && w is not null) { w.Write("quit\n"); w.Flush(); }
        }
        catch { /* 死んでいる */ }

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
