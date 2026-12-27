using System.Collections.Concurrent;
using Usia.Shared;

// ============================================================================
// Usia.Relay — spec.md v4.3 §11「多重化ルータ」。鍵を一切持たず、header だけ見て素通しする。
// ・読む: header(固定 28B + idLen)のみ。body(ct||tag16)は一切触れず byte-for-byte で転送、順序を変えない
// ・Registry: agentId → EngineLink(WS1本) / (agentId,sessionId) → GuiLink?(遅延生成 §11)
// ・キュー(agent link down 時): GUI→エージェント方向のみ FIFO。超過は新規を捨て CTL_ERR{BUFFER_OVERFLOW}
// ・エージェント→GUI 方向はキューしない(古い bestmove の後送りは有害)。peer は RTO 再送で回復する
// ・ログ: agentId/sessionId/seq/type/バイト数のみ。平文・鍵は一切出さない
// ============================================================================

var configPath = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "relay.json");
if (!File.Exists(configPath)) configPath = Path.Combine(Directory.GetCurrentDirectory(), "relay.json");
var cfg = RelayConfig.Load(File.Exists(configPath) ? configPath : null);

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(cfg.ListenUrls.ToArray());
// 平文ログ対策: リクエストボディ等は出さない。自前のアクセスログのみ使用
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

var app = builder.Build();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) }); // プロトコル層 ping。アプリ層 PING とは別物(§14)

var hub = new RelayHub(cfg, app.Logger);
app.Map("/relay", async context => await RelayEndpoint.RunAsync(context, hub).ConfigureAwait(false));

app.Logger.LogInformation("UsiRelay listening on {Urls} (maxConnections={Max}, queue={QFrames}/{QBytes})",
    string.Join(",", cfg.ListenUrls), cfg.MaxPendingHandshakes, cfg.SessionQueueFrames, cfg.SessionQueueBytes);
await app.RunAsync().ConfigureAwait(false);

// ============================================================================

/// <summary>接続単位の送信ロック付き link。エージェント link は複数 GUI から同時に送られるため直列化が必須。</summary>
internal sealed class Link(System.Net.WebSockets.WebSocket ws)
{
    public System.Net.WebSockets.WebSocket Ws { get; } = ws;
    private readonly SemaphoreSlim _tx = new(1, 1);

    public async Task SendAsync(byte[] frame, CancellationToken ct)
    {
        await _tx.WaitAsync(ct).ConfigureAwait(false);
        try { await Ws.SendAsync(frame, System.Net.WebSockets.WebSocketMessageType.Binary, true, ct).ConfigureAwait(false); }
        finally { _tx.Release(); }
    }

    public Task CloseAsync(ushort code, string reason) =>
        Ws.CloseAsync((System.Net.WebSockets.WebSocketCloseStatus)code, reason, CancellationToken.None);

    /// <summary>送信ロックを保持したまま一連の送出を実行する(§11 flush の「受付順を変えず」を保証するため 1 回の確保でまとめる)。</summary>
    public async Task WithTxAsync(Func<Task> action, CancellationToken ct)
    {
        await _tx.WaitAsync(ct).ConfigureAwait(false);
        try { await action().ConfigureAwait(false); } finally { _tx.Release(); }
    }

    /// <summary>_tx を保持した前提での送信(WithTxAsync の中でのみ使う)。</summary>
    public Task SendOwnedAsync(byte[] frame) =>
        Ws.SendAsync(frame, System.Net.WebSockets.WebSocketMessageType.Binary, true, CancellationToken.None);
}

/// <summary>agent link 不在時の GUI→エージェント中継キュー(FIFO・上限付き)。§11。</summary>
internal sealed class SessionQueue(int maxFrames, int maxBytes)
{
    private readonly LinkedList<byte[]> _frames = new();
    public long Bytes { get; private set; }
    /// <summary>直近の破棄範囲(CTL_ERR に載せる。メトリクスであり制御判断には使わない §11)。</summary>
    public ulong? DroppedFrom, DroppedTo;

    public bool TryEnqueue(byte[] frame)
    {
        if (_frames.Count >= maxFrames || Bytes + frame.Length > maxBytes) return false; // 超過時は「新規を捨て」
        _frames.AddLast(frame);
        Bytes += frame.Length;
        return true;
    }

    public void NoteDropped(ulong seq)
    {
        DroppedFrom ??= seq;
        DroppedTo = seq;
    }

    public IEnumerable<byte[]> Drain()
    {
        foreach (var f in _frames) yield return f;
        _frames.Clear();
        Bytes = 0;
    }
}

internal sealed class RelayHub(RelayConfig cfg, ILogger log)
{
    public RelayConfig Cfg { get; } = cfg;
    // key はバイト列の hex 文字列(平等な比較とログのため。平文可 §5)
    public readonly ConcurrentDictionary<string, Link> Agents = new();           // agentHex → EngineLink
    public readonly ConcurrentDictionary<(string AgentHex, string SessionHex), Link> Guis = new();
    private readonly ConcurrentDictionary<(string AgentHex, string SessionHex), SessionQueue> _queues = new();
    private long _globalQueueBytes;

    public static string Hex(byte[] v) => Convert.ToHexString(v);

    /// <summary>エージェント再接続時に flush すべきセッションキュー(§11「受付順を変えず flush MUST」)。</summary>
    public IEnumerable<((string AgentHex, string SessionHex) Key, SessionQueue Q)> QueuesSnapshot(string agentHex) =>
        _queues.Where(kv => kv.Key.AgentHex == agentHex).Select(kv => (kv.Key, kv.Value)).ToList();

    public void RemoveQueue((string AgentHex, string SessionHex) key) => _queues.TryRemove(key, out _);

    public IEnumerable<(string AgentHex, string SessionHex)> GuiKeysOfAgent(string agentHex) =>
        Guis.Keys.Where(k => k.AgentHex == agentHex).ToList();

    public bool TryAcquireGlobalQueue(long bytes)
    {
        while (true)
        {
            var cur = Interlocked.Read(ref _globalQueueBytes);
            if (cur + bytes > Cfg.GlobalQueueBytes) return false;
            if (Interlocked.CompareExchange(ref _globalQueueBytes, cur + bytes, cur) == cur) return true;
        }
    }

    public void ReleaseGlobalQueue(long bytes) => Interlocked.Add(ref _globalQueueBytes, -bytes);

    public SessionQueue QueueFor(string agentHex, string sessionHex) =>
        _queues.GetOrAdd((agentHex, sessionHex), _ => new SessionQueue(Cfg.SessionQueueFrames, Cfg.SessionQueueBytes));

    public void LogFrame(string dir, Link link, FrameHeader h, int len) =>
        // §11: 記録してよいのは agentId/sessionId/seq/type/バイト数のみ。body の内容は絶対に見ない・出さない
        log.LogInformation("[{Dir}] agent={Agent} sess={Sess} type={Type} stream={Stream} seq={Seq} bytes={Len}",
            dir, Wire.AgentIdToString(h.AgentId), JsonWire.B64(h.SessionId)[..Math.Min(8, 24)] + "..", h.Type, h.IsReliable ? "REL" : "LOSSY", h.Seq, len);

    public ILogger Log => log;
}

internal static class RelayEndpoint
{
    /// <summary>IP あたり接続レート (§12: 10/min)。スキャナ対策であり認証の補強ではない。</summary>
    private static readonly ConcurrentDictionary<string, (int Count, long WindowStartMs)> IpWindow = new();
    private static readonly object IpLock = new();
    private static int _activeConnections;

    public static async Task RunAsync(HttpContext context, RelayHub hub)
    {
        var log = hub.Log;
        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = StatusCodes.Status400BadRequest; return; }

        // ---- 接続制限 (§12 maxPendingHandshakes → 同時 WS 数として強制 + IP あたり 10/min。スキャナ対策で認証の補強ではない)----
        var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        bool rateOk;
        lock (IpLock)
        {
            var nowMs = Environment.TickCount64;
            if (!IpWindow.TryGetValue(ip, out var win) || nowMs - win.WindowStartMs > 60_000)
            {
                IpWindow[ip] = (1, nowMs);
                rateOk = true;
            }
            else if (win.Count < hub.Cfg.IpConnectionsPerMinute)
            {
                IpWindow[ip] = (win.Count + 1, win.WindowStartMs);
                rateOk = true;
            }
            else rateOk = false; // 窓は進めない(超過分を数えると終身締めになる)
        }
        if (!rateOk)
        {
            log.LogWarning("reject connection from {Ip}: per-IP rate limit ({PerMin}/min)", ip, hub.Cfg.IpConnectionsPerMinute);
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }

        var active = Interlocked.Increment(ref _activeConnections);
        if (active > hub.Cfg.MaxPendingHandshakes)
        {
            Interlocked.Decrement(ref _activeConnections);
            log.LogWarning("reject connection from {Ip}: max connections reached", ip);
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        try
        {
            using var ws = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            await ServeAsync(ws, hub, log).ConfigureAwait(false);
        }
        catch (System.Net.WebSockets.WebSocketException) { /* 切断・握りつぶし。再接続で回復する系 */ }
        catch (ProtocolViolation v) { log.LogWarning("protocol violation: {Msg} (close {Code})", v.Message, v.CloseCode); }
        finally { Interlocked.Decrement(ref _activeConnections); }
    }

    private static async Task ServeAsync(System.Net.WebSockets.WebSocket ws, RelayHub hub, ILogger log)
    {
        var link = new Link(ws);
        bool isAgentLink = false;
        string? agentHexSelf = null;
        var myGuiKeys = new HashSet<(string AgentHex, string SessionHex)>();

        try
        {
            while (ws.State == System.Net.WebSockets.WebSocketState.Open)
            {
                var frame = await ReceiveFullAsync(ws).ConfigureAwait(false);
                if (frame is null) break; // close received

                if (!Wire.TrySplit(frame, out var h, out _))
                    throw new ProtocolViolation("bad header", Wire.CloseCode.BadFrame);
                if (h!.Version != Wire.Version)
                    throw new ProtocolViolation($"unsupported ver {h.Version}", Wire.CloseCode.BadFrame);

                // ---- エージェントの宣言 (§11: CTL_ENGINE_ID で登録。生存中の重複は拒否 close 1008)----
                if (h.Type == FrameType.CtlEngineId && !isAgentLink)
                {
                    var selfHex = RelayHub.Hex(h.AgentId);
                    agentHexSelf = selfHex;
                    isAgentLink = true; // 途中で失敗しても finally の後始末が走るように先にたてる
                    var existing = hub.Agents.TryGetValue(selfHex, out var old) ? old : null;
                    if (existing is not null && existing.Ws.State == System.Net.WebSockets.WebSocketState.Open && !ReferenceEquals(existing, link))
                        throw new ProtocolViolation($"duplicate live agentId {Wire.AgentIdToString(h.AgentId)}", Wire.CloseCode.PolicyViolation);

                    // 登録〜キュー flush〜ヒントを 1 回の送信ロック確保でまとめて行う。
                    // ライブ転送も同じ Link._tx を通るため、flush 中のキュー済みフレームに新トラフィックが割り込めない(§11 MUST)
                    await link.WithTxAsync(async () =>
                    {
                        hub.Agents[selfHex] = link; // ロック保持中に登録 → flush 完了まで転送側は _tx で待つだけ
                        await FlushAndHintLocked(selfHex, link, hub).ConfigureAwait(false);
                    }, CancellationToken.None).ConfigureAwait(false);

                    isAgentLink = true;
                    log.LogInformation("agent registered: {Agent}", Wire.AgentIdToString(h.AgentId));
                    continue;
                }

                // ---- GUI 側: (agentId,sessionId) を見たら遅延登録 (§11)----
                var key = (AgentHex: RelayHub.Hex(h.AgentId), SessionHex: RelayHub.Hex(h.SessionId));
                if (!isAgentLink)
                {
                    if (!myGuiKeys.Contains(key))
                    {
                        myGuiKeys.Add(key);
                        hub.Guis[key] = link;
                        log.LogInformation("gui channel opened for agent={Agent}", Wire.AgentIdToString(h.AgentId));
                        if (hub.Agents.TryGetValue(key.AgentHex, out var agentLink) && IsOpen(agentLink))
                            await SafeSendAsync(agentLink, CtlHintFrame(FrameType.CtlChOpened, h.AgentId, h.SessionId), log).ConfigureAwait(false); // 非信頼ヒント
                    }

                    // GUI→エージェント: agent link が生きていれば素通し、いなければキュー(§11)
                    var agent = hub.Agents.TryGetValue(key.AgentHex, out var a) ? a : null;
                    if (agent is not null && IsOpen(agent))
                        await SafeSendAsync(agent, frame, log).ConfigureAwait(false);
                    else
                        QueueOrOverflow(key, h, frame, link, hub, log);
                }
                else
                {
                    // エージェント→GUI: 生存 GuiLink に素通し。不在時はキューしない(§11)。peer の RTO 再送に任せる
                    var gui = hub.Guis.TryGetValue(key, out var g) ? g : null;
                    if (gui is not null && IsOpen(gui))
                        await SafeSendAsync(gui, frame, log).ConfigureAwait(false);
                    else
                        log.LogInformation("[E->G drop(no link)] agent={Agent} sess={Sess} type={Type} seq={Seq}", Wire.AgentIdToString(h.AgentId), JsonWire.B64(h.SessionId)[..8] + "..", h.Type, h.Seq);
                }

                hub.LogFrame(isAgentLink ? "G<-A" : "G->A", link, h, frame.Length);
            }
        }
        catch (ProtocolViolation v)
        {
            log.LogWarning("closing: {Msg} code={Code}", v.Message, v.CloseCode);
            try { await link.CloseAsync(v.CloseCode, v.Message).ConfigureAwait(false); } catch { /* already gone */ }
        }
        finally
        {
            // ---- 後始末 ----
            if (isAgentLink && agentHexSelf is not null)
            {
                // 自分の link がまだ登録されているときだけ消す(重複拒否で throw した場合、他人の登録を消してはいけない)
                if (hub.Agents.TryGetValue(agentHexSelf, out var cur) && ReferenceEquals(cur, link))
                    hub.Agents.TryRemove(agentHexSelf, out _);
            }

            foreach (var key in myGuiKeys)
            {
                if (hub.Guis.TryGetValue(key, out var g) && ReferenceEquals(g, link))
                    hub.Guis.TryRemove(key, out _);

                // agent には GUI が消えたヒント(非信頼)。エージェント側は parking 判定に使う。
                // §8 の agentId 完全一致があるため、ターゲットセッションの実 agentId をそのまま載せること(偽 id は close(1003) される)
                if (hub.Agents.TryGetValue(key.AgentHex, out var agentLink) && IsOpen(agentLink))
                    await SafeSendAsync(agentLink, CtlHintFrame(FrameType.CtlChClosed, Convert.FromHexString(key.AgentHex), Convert.FromHexString(key.SessionHex)), log).ConfigureAwait(false);

                // キューは保持(エージェント再接続時の flush に使う)。寿命が来たら次回登録時にも掃除できる
            }
        }
    }

    /// <summary>Relay が生成する CTL ヒントフレーム(平文・非信頼)。§8 の agentId 完全一致に通すため、必ず対象セッションの実 agentId を載せる。
    /// seq/flags に意味はなく、LOSSY は「捨ててよい」の自己申告のみ。</summary>
    private static byte[] CtlHintFrame(FrameType type, byte[] agentId, byte[] sessionId) =>
        Wire.BuildFrame(agentId, sessionId, type, StreamKind.Lossy, 0, "{}"u8.ToArray());

    private static void QueueOrOverflow((string AgentHex, string SessionHex) key, FrameHeader h, byte[] frame, Link guiLink, RelayHub hub, ILogger log)
    {
        var q = hub.QueueFor(key.AgentHex, key.SessionHex);
        if (hub.TryAcquireGlobalQueue(frame.Length))
        {
            if (q.TryEnqueue(frame)) return;
            hub.ReleaseGlobalQueue(frame.Length);
        }

        // 超過: 新規を捨て、CTL_ERR を GUI に通知(E2E 側は stall→再送 or RETRY_EXHAUSTED で整合させる §11)
        q.NoteDropped(h.Seq);
        var err = Wire.BuildFrame(h.AgentId, h.SessionId, FrameType.CtlErr, StreamKind.Reliable, 0,
            JsonWire.CtlErr("BUFFER_OVERFLOW", h.SessionId, q.DroppedFrom, q.DroppedTo));
        SafeSendAsync(guiLink, err, log).FireAndForget(log);
    }

    /// <summary>エージェント再接続時のキュー flush(§11「受付順を変えず flush MUST」)+既知 GUI チャネルの CH_OPENED ヒント。
    /// 呼び出し側(Link.WithTxAsync)が送信ロックを保持していること。ライブ転送も同じロックに並ぶため順序が壊れない。</summary>
    private static async Task FlushAndHintLocked(string agentHex, Link agentLink, RelayHub hub)
    {
        foreach (var (key, q) in hub.QueuesSnapshot(agentHex))
        {
            foreach (var f in q.Drain())
            {
                hub.ReleaseGlobalQueue(f.Length);
                await agentLink.SendOwnedAsync(f).ConfigureAwait(false);
            }
            hub.RemoveQueue(key);
        }

        foreach (var key in hub.GuiKeysOfAgent(agentHex))
        {
            var hint = CtlHintFrame(FrameType.CtlChOpened, Convert.FromHexString(key.AgentHex), Convert.FromHexString(key.SessionHex));
            await agentLink.SendOwnedAsync(hint).ConfigureAwait(false);
        }
    }

    private static bool IsOpen(Link? l) => l is not null && l.Ws.State == System.Net.WebSockets.WebSocketState.Open;

    /// <summary>転送失敗(相手が死んだ等)は握ってログのみ。キュー機構と再接続が回復する。</summary>
    private static async Task SafeSendAsync(Link link, byte[] frame, ILogger log)
    {
        try { await link.SendAsync(frame, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception e) { log.LogDebug("forward failed: {E}", e.GetType().Name); }
    }

    /// <summary>EndOfMessage までアセンブル。maxFrameBytes 超過は close(1009)(§12)。</summary>
    private static async Task<byte[]?> ReceiveFullAsync(System.Net.WebSockets.WebSocket ws)
    {
        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        while (true)
        {
            var r = await ws.ReceiveAsync(buf, CancellationToken.None).ConfigureAwait(false);
            if (r.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) return null;
            if (r.MessageType != System.Net.WebSockets.WebSocketMessageType.Binary)
                throw new ProtocolViolation("non-binary message", Wire.CloseCode.BadFrame);

            ms.Write(buf, 0, r.Count);
            if (ms.Length > Wire.MaxFrameBytes)
                throw new ProtocolViolation($"frame exceeds maxFrameBytes({Wire.MaxFrameBytes})", Wire.CloseCode.TooBig);
            if (r.EndOfMessage) return ms.ToArray();
        }
    }
}

internal static class TaskExtensions
{
    public static async void FireAndForget(this Task t, ILogger log)
    {
        try { await t.ConfigureAwait(false); } catch (Exception e) { log.LogDebug("bg task failed: {E}", e.Message); }
    }
}
