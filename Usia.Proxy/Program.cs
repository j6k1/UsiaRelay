using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Usia.Shared;

namespace Usia.Proxy;

// ============================================================================
// UsiProxy — spec.md v4.3 §3。GUI からは「USI エンジンプロセス」に見える stdio façade。
//
// ・stdin: GUI の USI コマンド → すべて RELIABLE で送信(§9.1 方向別既定。stop 等の見落とし防止)
// ・stdout: peer(agent)からの USI 行。理由通知はコメント行 `# UsiaProxy:`(USI は `#` を無視する §10)
// ・WS 自動再接続(backoff)。セッション状態は RAM に保ったまま transport だけ貼り替える——
//  再接続時の再ハンドシェイクは禁止(§11「VPS 再起動後も CTL_ENGINE_ID 再宣告だけで復旧」の対)
// ・quit: RELIABLE で送り、ACK(SendDrained)か 2×rtoBaseMs まで待ってから WS を閉じる(§9.2 MUST)
// ============================================================================

internal static class Program
{
    private const int ExitOk = 0;
    private const int ExitFatal = 1;   // プロトコル違反・拒否(NO_CAPACITY 等)。GUI はエンジンの死として扱う
    private const int ExitConfig = 2;

    private static async Task<int> Main(string[] args)
    {
        try
        {
            return await RunAsync(args).ConfigureAwait(false);
        }
        catch (ConfigException e)
        {
            Log.Err($"config error: {e.Message}");
            return ExitConfig;
        }
        catch (Exception e)
        {
            Log.Err($"unhandled: {e}");
            return ExitFatal;
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        // §14: UTF-8 明示。CP932 のマシンで日本語棋士名・定数評価が文字化けするのを防ぐ(GUI との stdio そのもの)
        try { Console.OutputEncoding = Log.Utf8NoBom; } catch (IOException) { /* リダイレクト設定済みなら触れない */ }
        try { Console.InputEncoding = Log.Utf8NoBom; } catch (IOException) { }

        var configPath = ResolveConfigPath(args);
        if (configPath is null) throw new ConfigException("guiproxy.json not found (pass path as argv[0] or place next to the exe / in cwd)");
        var cfg = ProxyConfig.Load(configPath);
        Log.Info($"starting: endpoint={cfg.Endpoint} agentId=\"{Wire.AgentIdToString(cfg.AgentIdUtf8)}\" engine={cfg.Engine}");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); }; // GUI による kill は通常終了

        var exitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool quitRequested = false; // stdin ループが「quit を送って flush 待ち」の状態に入ったこと(その後来る close は正常)

        var session = new SecureSession(cfg.AgentIdUtf8, cfg.Key32, new ChannelParams(), SecureSession.Role.Initiator);
        session.LineReceived += line => Log.Out(line);              // peer → GUI の stdout へそのまま
        session.ControlNotice += (code, detail) => Log.Info($"ctl {code} {detail}"); // 非信頼ヒントは観測のみ(§5.1)
        session.ClosedByPeer += why =>
        {
            if (!quitRequested) Log.Out($"# UsiaProxy: session closed ({why})"); // §10: 無言死ではなく理由を出す
            exitTcs.TrySetResult(quitRequested ? ExitOk : ExitFatal);
        };

        var connectTask = ConnectLoopAsync(session, cfg, cts.Token, exitTcs);
        // .NET 10 の Console.In.ReadLineAsync(ct) はリダイレクト済み stdin に対し同期的にブロックする。
        // Task.Run で別スレッドに逃がさないと StdinPump の同期プロローグが RunAsync を凍らせ、
        // ClosedByPeer が exitTcs を設定しても WhenAny に届かない(e2e phase B で発見: 拒否後も EOF まで居座った)
        var stdinTask = Task.Run(() => StdinPumpAsync(session, cts.Token, exitTcs, v => quitRequested = v));

        // stdin ループは終了コードを持つ。接続ループの致命的エラーは exitTcs 経由で合流する。
        // 読み取りは exitTcs 優先:StdinPump は return 直前に必ず TrySetResult するので、
        // 「最初に閉じた側の理由」が常に勝つ(WhenAny が両済みから第 1 引数を返す順序 Tie-break に依存しない)
        int code;
        await Task.WhenAny(stdinTask, exitTcs.Task).ConfigureAwait(false);
        code = exitTcs.Task.IsCompleted ? exitTcs.Task.Result : stdinTask.Result;

        cts.Cancel();
        try { await connectTask.ConfigureAwait(false); } catch { /* 落ちていても終了処理なので握る */ }
        try { await Task.WhenAny(stdinTask, Task.Delay(1500)).ConfigureAwait(false); } catch { /* quit flush に最後の猶予だけ待つ */ }
        await session.DisposeAsync().ConfigureAwait(false);

        Log.Info($"exit code={code}");
        return code;
    }

    private static string? ResolveConfigPath(string[] args)
    {
        if (args.Length > 0) return File.Exists(args[0]) ? args[0] : throw new ConfigException($"config file not found: {args[0]}");
        foreach (var dir in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var p = Path.Combine(dir, "guiproxy.json");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    // ================= GUI stdin → RELIABLE (§9.1) =================

    private static async Task<int> StdinPumpAsync(SecureSession session, CancellationToken ct, TaskCompletionSource<int> exitTcs, Action<bool> setQuit)
    {
        bool sawQuitLine = false;
        while (!ct.IsCancellationRequested)
        {
            string? line;
            try { line = await Console.In.ReadLineAsync(ct).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or OperationCanceledException) { line = null; }

            if (line is null) break; // stdin EOF(GUI が閉じた)
            if (line.Length == 0) continue;

            session.SendLine(line, StreamClassifier.GuiToEngine);
            if (FirstToken(line).Equals("quit", StringComparison.OrdinalIgnoreCase)) { sawQuitLine = true; break; }
        }

        // §9.2 MUST: EOF/quit でまず quit(RELIABLE)を送り、ACK か 2×rtoBaseMs まで待ってから WS を閉じる
        setQuit(true);
        if (!sawQuitLine && !session.IsClosed) session.SendLine("quit", StreamKind.Reliable);

        var deadline = Environment.TickCount64 + 2 * DefaultRtoMs;
        while (Environment.TickCount64 < deadline && !session.SendDrained && !session.IsClosed)
            await Task.Delay(50, CancellationToken.None).ConfigureAwait(false); // ACK を待つ。来なければ素で閉じる

        try { await session.CloseAsync("GUI quit", Wire.CloseCode.Normal).ConfigureAwait(false); } catch { /* 相手不在は想定内 */ }
        exitTcs.TrySetResult(ExitOk);
        return ExitOk;
    }

    private const int DefaultRtoMs = 1500; // ChannelParams.RtoBaseMs の既定と揃える(§12)

    // ================= 接続・受信ループ (§3/§11: transport だけ貼り替え、セッションは RAM) =================

    private static async Task ConnectLoopAsync(SecureSession session, ProxyConfig cfg, CancellationToken ct, TaskCompletionSource<int> exitTcs)
    {
        int attempt = 0;
        while (!ct.IsCancellationRequested && !session.IsClosed)
        {
            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20); // WS ping。アプリ層 PING(§12)とは別物

            Func<byte[], CancellationToken, Task>? sendClosure = null;
            try
            {
                await ws.ConnectAsync(new Uri(cfg.Endpoint), ct).ConfigureAwait(false);

                var wsTx = new SemaphoreSlim(1, 1); // pump の送信と HS_INIT / quit 経路の direct send を直列化
                sendClosure = async (frame, c) =>
                {
                    await wsTx.WaitAsync(c).ConfigureAwait(false);
                    try { await ws.SendAsync(frame, WebSocketMessageType.Binary, true, c).ConfigureAwait(false); }
                    finally { wsTx.Release(); }
                };

                var closeTransport = async (ushort code, string reason) =>
                {
                    try { await ws.CloseOutputAsync((WebSocketCloseStatus)code, reason, CancellationToken.None).ConfigureAwait(false); } catch { /* 相手は死んでいる */ }
                };

                session.AttachTransport(sendClosure, closeTransport);

                // ハンドシェイクはプロセス lifetime で 1 回だけ。再接続で再送してはいけない(§10/§11 v4.3)
                if (!session.HandshakeStarted && !session.IsEstablished)
                {
                    var hs = session.BuildHandshakeStart(cfg.Engine); // ここで sessionId が生まれる
                    Log.Info($"HS_INIT sent (sessionId={JsonWire.B64(session.SessionId!)[..8]}..)");
                    await sendClosure(hs, ct).ConfigureAwait(false);
                }

                attempt = 0;
                await ReceiveLoopAsync(ws, session, exitTcs, ct).ConfigureAwait(false);
            }
            catch (ProtocolViolation v)
            {
                // §7/§8: 改ざん・手順違反は切断が正。平文は一切出さない(v.Message は型と番号のみ)
                Log.Out($"# UsiaProxy: protocol error ({v.Message})");
                try { await ws.CloseOutputAsync((WebSocketCloseStatus)v.CloseCode, "protocol", CancellationToken.None).ConfigureAwait(false); } catch { }
                exitTcs.TrySetResult(ExitFatal);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e) when (e is WebSocketException or IOException or SocketException or HttpRequestException)
            {
                Log.Info($"transport lost: {e.GetType().Name} — reconnecting (session state kept in RAM)");
            }
            finally
            {
                if (sendClosure is not null) session.NotifyTransportLost(sendClosure); // identity guard 済み。新 transport は殺さない
            }

            if (ct.IsCancellationRequested || session.IsClosed) break;
            var delay = Backoff(attempt++);
            Log.Info($"reconnect in {delay.TotalSeconds:F1}s (attempt {attempt})");
            try { await Task.Delay(delay, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    private static async Task ReceiveLoopAsync(ClientWebSocket ws, SecureSession session, TaskCompletionSource<int> exitTcs, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ms.SetLength(0);
            while (true)
            {
                var r = await ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close) return; // relay の切断 → 再接続対象
                if (r.MessageType != WebSocketMessageType.Binary) throw new ProtocolViolation("non-binary message", Wire.CloseCode.BadFrame);

                ms.Write(buf, 0, r.Count);
                if (ms.Length > Wire.MaxFrameBytes) throw new ProtocolViolation($"frame exceeds maxFrameBytes({Wire.MaxFrameBytes})", Wire.CloseCode.TooBig); // §12 close(1009)
                if (r.EndOfMessage) break;
            }

            try { await session.HandleFrameAsync(ms.ToArray()).ConfigureAwait(false); }
            catch (ProtocolViolation)
            {
                exitTcs.TrySetResult(ExitFatal);
                throw; // ConnectLoop の共通処理(close + ログ)に委ねる
            }
        }
    }

    /// <summary>1s × 2^n を 60s まで、±30% ジッタ(§15。RemoteAgent と同じ方針)。</summary>
    private static TimeSpan Backoff(int attempt)
    {
        double baseSec = Math.Min(60.0, Math.Pow(2, Math.Min(attempt, 10)));
        return TimeSpan.FromSeconds(Math.Clamp(baseSec * (1.0 + Random.Shared.NextDouble() * 0.6 - 0.3), 0.5, 78));
    }

    private static string FirstToken(string line)
    {
        int i = 0;
        while (i < line.Length && (line[i] == ' ' || line[i] == '\t')) i++;
        int j = i;
        while (j < line.Length && line[j] != ' ' && line[j] != '\t') j++;
        return line[i..j];
    }

    /// <summary>stdout=GUI へのエンジン出力(stdout)、stderr=運用ログ。ロックして行の混線を防ぐ。</summary>
    private static class Log
    {
        public static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        private static readonly object StdoutLock = new();

        /// <summary>GUI に「エンジン出力」として見せる行(USI 本体 + `#` コメント)。</summary>
        public static void Out(string line)
        {
            lock (StdoutLock)
            {
                try { Console.Out.WriteLine(line); Console.Out.Flush(); } catch (IOException) { /* GUI が先に死んだ */ }
            }
        }

        public static void Info(string msg) => Write("info ", msg);
        public static void Err(string msg) => Write("error", msg);

        private static void Write(string level, string msg)
        {
            try { Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] [{level}] [proxy] {msg}"); } catch (IOException) { }
        }
    }
}
