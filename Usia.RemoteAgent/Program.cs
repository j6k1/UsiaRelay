using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Usia.Shared;

namespace Usia.RemoteAgent;

// ============================================================================
// UsiRemoteAgent — spec.md v4.3 §10/§15。自宅 PC でエンジンを抱える responder 側エンドポイント。
//
// ・起動時: WS 接続 + CTL_ENGINE_ID のみ。セッション 0 件・エンジン 0 個(まっさら起動 MUST)
// ・WS は自動再接続(backoff 1s→60s ±30%ジッタ)。セッション状態は RAM に保持したまま transport を貼り替える
// ・運用は手動起動原則。例外落下は catch-all でログして非ゼロ終了(watchdog バッチが 3s 後に再開、設定エラー=2 は停止)
// ============================================================================

internal static class Program
{
    private const int ExitOk = 0;
    private const int ExitCrash = 1;   // watchdog: 再起動対象
    private const int ExitConfig = 2;  // watchdog: 停止(設定ミスをループさせない)

    private static async Task<int> Main(string[] args)
    {
        var log = new AgentLog("agent");
        try
        {
            return await RunAsync(args, log).ConfigureAwait(false);
        }
        catch (ConfigException e)
        {
            log.Err($"config error: {e.Message}");   // §10: 握りつぶさず必ずログしてから落ちる
            return ExitConfig;
        }
        catch (OperationCanceledException)
        {
            log.Info("shutdown requested");
            return ExitOk;
        }
        catch (Exception e)
        {
            log.Err($"unhandled: {e}");
            return ExitCrash;
        }
    }

    private static async Task<int> RunAsync(string[] args, AgentLog log)
    {
        var configPath = ResolveConfigPath(args);
        if (configPath is null) throw new ConfigException("remoteagent.json not found (pass path as argv[0] or place next to the exe / in cwd)");
        var cfg = RemoteAgentConfig.Load(configPath);
        log.Info($"starting: endpoint={cfg.Endpoint} agentId=\"{Wire.AgentIdToString(cfg.AgentIdUtf8)}\" engines={cfg.Engines.Count} maxEngines={cfg.MaxEngines} config={configPath}");

        using var shutdownCts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdownCts.Cancel(); }; // §10: Ctrl+C でも幽霊プロセスを残さない回収経路に入る

        var hub = new AgentHub(cfg, log);
        using var loopLifetime = CancellationTokenSource.CreateLinkedTokenSource(shutdownCts.Token);

        // parking 監視 + プロトコル wdog + 死んだセッションの掃除(5s 周期)
        _ = SweepLoopAsync(hub, loopLifetime.Token);

        await ConnectLoopAsync(hub, cfg, log, shutdownCts.Token).ConfigureAwait(false);

        hub.ShutdownAll(); // 終了時: エンジンを quit → kill で回収(§10 クリーンスタート。状態は一切残さない)
        return ExitOk;
    }

    private static string? ResolveConfigPath(string[] args)
    {
        if (args.Length > 0) return File.Exists(args[0]) ? args[0] : throw new ConfigException($"config file not found: {args[0]}");
        foreach (var dir in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var p = Path.Combine(dir, "remoteagent.json");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    // ================= 再接続ループ (§15: backoff 1s→60s ±30%ジッタ) =================

    private static async Task ConnectLoopAsync(AgentHub hub, RemoteAgentConfig cfg, AgentLog log, CancellationToken ct)
    {
        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            using var ws = new ClientWebSocket();
            // §14: underlying socket の TCP_NODELAY は .NET の既定で有効。アプリ層 keepalive は PING とは別物の WS ping
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            // maxReceivedMessageSize に相当するオプションは ClientWebSocket には存在しないため、
            // maxFrameBytes(§12)は ReceiveLoopAsync 側の組み立て時チェックで強制し超過は close(1009)

            Func<byte[], CancellationToken, Task>? sendClosure = null;
            try
            {
                await ws.ConnectAsync(new Uri(cfg.Endpoint), ct).ConfigureAwait(false);

                // ClientWebSocket は同時 SendAsync 不可。セッション横断で送信を直列化する 1 本のロックを closure に焼く
                var wsTx = new SemaphoreSlim(1, 1);
                sendClosure = async (frame, c) =>
                {
                    await wsTx.WaitAsync(c).ConfigureAwait(false);
                    try { await ws.SendAsync(frame, WebSocketMessageType.Binary, true, c).ConfigureAwait(false); }
                    finally { wsTx.Release(); }
                };

                // 既存セッションを新しい transport に貼り替え。再接続ゲート(§9.2)が走り、peer の ACK で解除される
                hub.AttachAll(sendClosure);

                // CTL_ENGINE_ID: 宣言内容はヘッダの agentId そのもの (§5)。平文・body {}
                await sendClosure(Wire.BuildFrame(cfg.AgentIdUtf8, new byte[Wire.SessionIdBytes], FrameType.CtlEngineId, StreamKind.Lossy, 0, "{}"u8.ToArray()), ct).ConfigureAwait(false);
                attempt = 0; // WS ハンドシェイク + 宣言送信まで通った = relay は到達可能。以後の切断からバックオフを積み直す
                log.Info($"connected to {cfg.Endpoint} (re-attached sessions: {hub.Count})");

                await ReceiveLoopAsync(ws, hub, log, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (ProtocolViolation v)
            {
                // §7/§8: タグ改ざん(1002)や手順違反は transport を落としてから再接続。セッション状態自体は RAM に生き続ける
                log.Warn($"protocol violation ({v.Message}) → closing ws({v.CloseCode}) and reconnecting");
                try { await ws.CloseOutputAsync((WebSocketCloseStatus)v.CloseCode, "protocol", CancellationToken.None).ConfigureAwait(false); } catch { /* 相手は死んでいる */ }
            }
            catch (Exception e) when (e is WebSocketException or IOException or SocketException or HttpRequestException)
            {
                log.Warn($"transport lost: {e.GetType().Name}: {e.Message}");
            }
            finally
            {
                hub.DetachAll(sendClosure); // この iteration の closure がまだ現役のセッションだけ外す(Identity guard 済み)
            }

            if (ct.IsCancellationRequested) break;

            var delay = Backoff(attempt++);
            log.Info($"reconnect in {delay.TotalSeconds:F1}s (attempt {attempt})");
            try { await Task.Delay(delay, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>1s × 2^n を 60s まで、±30% ジッタ( thundering herd 対策。§15)。</summary>
    private static TimeSpan Backoff(int attempt)
    {
        double baseSec = Math.Min(60.0, Math.Pow(2, Math.Min(attempt, 10)));
        double jitter = 1.0 + (Random.Shared.NextDouble() * 0.6 - 0.3);
        return TimeSpan.FromSeconds(Math.Clamp(baseSec * jitter, 0.5, 78));
    }

    private static async Task ReceiveLoopAsync(ClientWebSocket ws, AgentHub hub, AgentLog log, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ms.SetLength(0);
            while (true)
            {
                var r = await ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close) { log.Info($"relay closed ws ({r.CloseStatus?.ToString() ?? "?"})"); return; }
                if (r.MessageType != WebSocketMessageType.Binary) throw new ProtocolViolation("non-binary message", Wire.CloseCode.BadFrame);

                ms.Write(buf, 0, r.Count);
                if (ms.Length > Wire.MaxFrameBytes) throw new ProtocolViolation($"frame exceeds maxFrameBytes({Wire.MaxFrameBytes})", Wire.CloseCode.TooBig); // §12 close(1009)
                if (r.EndOfMessage) break;
            }

            await hub.DispatchAsync(ms.ToArray(), log, ct).ConfigureAwait(false);
        }
    }

    private static async Task SweepLoopAsync(AgentHub hub, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) hub.Sweep();
        }
        catch (OperationCanceledException) { /* shutdown */ }
    }
}

// ============================================================================

/// <summary>sessionId(hex) → EngineSession のルータ + キャパ管理(§9.3 maxEngines/LRU)。単一受信ループからしか触らないが念のため concurrent。</summary>
internal sealed class AgentHub(RemoteAgentConfig cfg, AgentLog log)
{
    private readonly ConcurrentDictionary<string, EngineSession> _sessions = [];
    private readonly object _capacityLock = new();

    /// <summary>現役 WS の送信関数。受信ディスパッチ中に生まれるセッション(HS_INIT 応答など)も
    /// これで即座にアタッチしなければならない——未アタッチだと SecureSession の transport が無く、
    /// HS_RESP/AUTH 以降の全フレームがポンプで捨てられる(e2e で発見)。</summary>
    private Func<byte[], CancellationToken, Task>? _liveSend;

    // 共有 WS では closeTransport は no-op: セッション一つの CH_CLOSE/失敗で全体の WS を切ってはいけない。
    // transport を落とす判断(改ざん 1002 など)は ConnectLoop の ProtocolViolation 経路が全体をやる
    private static readonly Func<ushort, string, Task> SharedWsClose = (_, _) => Task.CompletedTask;

    public int Count => _sessions.Count;

    public void AttachAll(Func<byte[], CancellationToken, Task> send)
    {
        _liveSend = send;
        foreach (var s in _sessions.Values) s.Session.AttachTransport(send, SharedWsClose);
    }

    public void DetachAll(Func<byte[], CancellationToken, Task>? lostSend)
    {
        if (lostSend is null) return;
        if (ReferenceEquals(_liveSend, lostSend)) _liveSend = null; // 失効した closure が現役のものなら消す
        foreach (var s in _sessions.Values) s.Session.NotifyTransportLost(lostSend); // identity guard: 新しい貼り替え済み transport は殺さない
    }

    public async Task DispatchAsync(byte[] frame, AgentLog log, CancellationToken ct)
    {
        if (!Wire.TrySplit(frame, out var h, out var body)) throw new ProtocolViolation("bad header", Wire.CloseCode.BadFrame);
        if (h!.Version != Wire.Version) throw new ProtocolViolation($"unsupported wire version {h.Version}", Wire.CloseCode.BadFrame);

        // 宣言系 CTL は agentId チェックの対象外(agentId=自分のはず。不一致は単に無視してよい平文ヒント)
        var sidHex = Convert.ToHexString(h.SessionId);

        switch (h.Type)
        {
            case FrameType.CtlChOpened:
                Touch(sidHex, true, log);
                return;

            case FrameType.CtlChClosed:
                Touch(sidHex, false, log);
                return;

            case FrameType.CtlErr:
                log.Warn($"relay CTL_ERR sess={Short(sidHex)} body={SafeUtf8(body)}"); // 平文の転送系通知のみ。鍵・平文は載らない §11
                return;

            case FrameType.HsInit when !_sessions.ContainsKey(sidHex):
                await AcceptHandshakeAsync(sidHex, frame, log).ConfigureAwait(false);
                return;

            default: // AEAD / AUTH / 既存セッションの HS(重複→HandleFrameAsync が close(1008) §8)
                if (_sessions.TryGetValue(sidHex, out var target))
                {
                    await target.Session.HandleFrameAsync(frame).ConfigureAwait(false);
                    return;
                }
                // 未知 sessionId の AEAD は無害な残骸(§11「AEAD が通らなければ無害」)。鍵文脈すらないので黙って破棄
                log.Info($"drop frame for unknown session={Short(sidHex)} type={h.Type}");
                return;
        }
    }

    private void Touch(string sidHex, bool present, AgentLog log)
    {
        if (_sessions.TryGetValue(sidHex, out var s)) s.OnPeerHint(present);
        else log.Info($"CTL_CH_{(present ? "OPENED" : "CLOSED")} for unknown session={Short(sidHex)} (ignored — non-reliable hint §5.1)");
    }

    private async Task AcceptHandshakeAsync(string sidHex, byte[] frame, AgentLog log)
    {
        var sec = new SecureSession(cfg.AgentIdUtf8, cfg.Key32, ChannelParams.FromConfig(cfg), SecureSession.Role.Responder);
        var eng = new EngineSession(sec, sidHex, cfg, log);

        // HS_INIT を処理する前に現役 transport を貼る(HS_RESP/AUTH が即送出できるように)
        if (_liveSend is { } live) sec.AttachTransport(live, SharedWsClose);
        // 先に登録してから HS_INIT を流す: 以降の AUTH/ACK がこのセッションにルーティングされる。
        // 重複 sessionId(生存中)は HandleFrameAsync の §8 手順チェックで close(1008) になる
        _sessions[sidHex] = eng;
        try { await sec.HandleFrameAsync(frame).ConfigureAwait(false); }
        catch
        {
            _sessions.TryRemove(sidHex, out _);
            eng.Dispose();
            throw; // transport は ConnectLoop 側で落とす
        }

        log.Info($"HS_INIT sess={Short(sidHex)} engine=\"{sec.EngineRequested}\" queued (active sessions={_sessions.Count})");
        await AcceptWithCapacityAsync(eng, log).ConfigureAwait(false);
    }

    /// <summary>maxEngines キャパ確認。満杯なら「最も古い切断中(parking)セッション」を LRU で退避し、対象がなければ NO_CAPACITY を平文で返す(§9.3/§16-9)。</summary>
    private Task AcceptWithCapacityAsync(EngineSession fresh, AgentLog log)
    {
        EngineSession? evict = null;
        lock (_capacityLock)
        {
            if (_sessions.Count <= cfg.MaxEngines) return StartAsync(fresh, log); // 自分(HS_INIT 済みの fresh)を含んだ数

            var candidates = _sessions.Values
                .Where(s => !s.PeerPresent && !ReferenceEquals(s, fresh))
                .OrderBy(s => s.LastPeerActiveMs)   // 「最も古い切断中」= peer 活動が最古
                .ToList();
            if (candidates.Count == 0)
            {
                log.Warn($"NO_CAPACITY for sess={Short(fresh.SessionHex)} (maxEngines={cfg.MaxEngines} all busy)");
                Reject(fresh, "NO_CAPACITY"); // エンジンは起動しない。平文 HS_RESP{ok:false}(§6 v4.3)で GUI 側に組み直させる
                return Task.CompletedTask;
            }

            evict = candidates[0];
            _sessions.TryRemove(evict.SessionHex, out _);
        }

        // 退避はロックの外で(CH_CLOSE/quit で await するため)。旧セッションの回収と新エンジン起動は独立に進めてよい
        log.Warn($"LRU evict sess={Short(evict!.SessionHex)} to make room for new session");
        evict.Destroy("EVICTED maxEngines");

        // evict のエンジン kill(最大 2s)を待たずに新規を起動してよい: プロセスは別。slot は dict で空いた
        return StartAsync(fresh, log);
    }

    private static Task StartAsync(EngineSession eng, AgentLog log) =>
        eng.StartEngineAsync(CancellationToken.None).ContinueWith(t =>
        {
            if (t.Exception is { } ex) log.Err($"session={Short(eng.SessionHex)} engine startup crashed: {ex.GetBaseException()}");
        }, TaskScheduler.Default);

    private void Reject(EngineSession eng, string reason)
    {
        _sessions.TryRemove(eng.SessionHex, out _);
        try { eng.RejectHandshake(reason); } catch (Exception e) { log.Warn($"reject failed for sess={Short(eng.SessionHex)}: {e.GetType().Name}"); }
        eng.Dispose(); // エンジンは起動していないのでプロセス回収は no-op。SecureSession のループだけを止める
    }

    /// <summary>parking 上限チェックと、クローズ済みセッションの掃除。</summary>
    public void Sweep()
    {
        foreach (var (hex, s) in _sessions.ToArray())
        {
            s.SearchingTick(); // 探索中の診断心拍(エンジン無応答 vs リレー取りこぼしの現場切り分け)
            s.WatchdogTick();  // プロトコル wdog(§14 v4.3.5): GUI の usi/isready にエンジンが応答しなければ理由付きで閉じる
            if (s.ParkingExpired(out var why))
            {
                if (_sessions.TryRemove(hex, out var dead))
                {
                    log.Info($"parking limit: sess={Short(hex)} ({why})");
                    dead.Destroy(why);
                }
            }
            else if (s.IsClosing && s.Session.IsClosed)
            {
                _sessions.TryRemove(hex, out var done);
                done?.Dispose(); // 片付け済みのセッションをルータから外す(同じ sessionId の HS が来たら新規として扱われる)
            }
        }
    }

    public void ShutdownAll()
    {
        foreach (var hex in _sessions.Keys.ToArray())
            if (_sessions.TryRemove(hex, out var s)) s.Dispose();
    }

    private static string Short(string hex) => hex[..Math.Min(8, hex.Length)];

    private static string SafeUtf8(byte[] b)
    {
        try { return Encoding.UTF8.GetString(b); } catch { return $"<{b.Length}B>"; }
    }
}
