using System.Diagnostics;
using Usia.Shared;

namespace Usia.RemoteAgent;

/// <summary>
/// 1 sessionId ↔ 1 エンジン子プロセス ↔ 1 SecureSession(Responder)。spec.md v4.3 §6 step2 / §9.3 / §10。
///
/// ・起動: usi → (id/option/uciok を捕捉) → isready → readyok で RespondHandshake(ok)。
///   捕捉したブート出力は Established イベント時に RELIABLE で一斉配送する(§9.1: GUI の設定に影響する行は RELIABLE)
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

    // parking 状態(§9.3)
    public bool PeerPresent { get; private set; } = true;
    public long LastPeerActiveMs { get; private set; } = NowMs;   // LRU は「最も古い切断中」から選ぶ
    private long _engineBusySinceMs = -1;             // go を送って bestmove 未着の間だけ >=0

    private readonly TaskCompletionSource<bool> _uciokSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
        proc.ErrorDataReceived += (_, _) => { /* 捨て読み。デッドロック防止のみが目的 */ };
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) OnEngineLine(e.Data); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        await WriteToEngineAsync("usi").ConfigureAwait(false);

        // uciok → isready → readyok。全体は handshakeTimeoutMs(15s) の内側(SecureSession 側の期限が同時に走る)
        var done = await Task.WhenAny(_uciokSeen.Task, Task.Delay(TimeSpan.FromSeconds(12), CancellationToken.None)).ConfigureAwait(false);
        if (done != _uciokSeen.Task || ct.IsCancellationRequested)
        {
            RespondSafe(false, "ENGINE_NO_UCIOK");
            Destroy("engine did not answer usi");
            return;
        }

        await WriteToEngineAsync("isready").ConfigureAwait(false);
        done = await Task.WhenAny(_readyOkSeen.Task, Task.Delay(TimeSpan.FromSeconds(12), CancellationToken.None)).ConfigureAwait(false);
        if (done != _readyOkSeen.Task)
        {
            RespondSafe(false, "ENGINE_NO_READYOK");
            Destroy("engine did not answer isready");
            return;
        }

        // ここから先で HS の相手は AUTH を送ってくる。readyok までの stdout は Established 時に RELIABLE flush(OnEstablished)
        _log.Info($"session={SidShort} engine ready (uciok+readyok seen), responding HS ok");
        RespondSafe(true, null);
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
        if (token.Equals("uciok", StringComparison.OrdinalIgnoreCase)) _uciokSeen.TrySetResult(true);
        else if (StreamClassifier.IsEngineReadyOk(line)) _readyOkSeen.TrySetResult(true);

        string? toSend;
        lock (_lock)
        {
            if (token.Equals("bestmove", StringComparison.OrdinalIgnoreCase)) _engineBusySinceMs = -1;

            // ブート期(=確立前のイベント通知前)は捕捉するだけ。
            // OnEstablished は SecureSession の内部ロック内から呼ばれるため、この分岐以降の SendLine より必ず先に ring へ載る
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
        List<string> pending;
        lock (_lock)
        {
            pending = [.. _bootLines];
            _bootLines.Clear();
            _bootFlushed = true;
        }
        // 起動出力(id/option/uciok/readyok)を RELIABLE で先頭に配送(§9.1)。
        // SecureSession の内部ロック内から呼ばれており、同時に走る送信(SendLine は同じロックを待つ)より確実に先になる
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
