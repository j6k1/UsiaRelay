using System.Text;
using System.Threading.Channels;

namespace Usia.Shared;

/// <summary>
/// spec.md v4.3 §6 ハンドシェイク + §7 AEAD + §8 受信検証 + §9 2系統ストリーム/ACK/再送 の本体。
/// Proxy(Initiator) と RemoteAgent(Responder) が共通で使う。1 インスタンス = 1 セッション。
///
/// ・送信はすべて tx channel に積んで単一ポンプが FIFO で送出する。seq 予約〜ring push〜enqueue は
///   ロック内で原子に行うため順序が崩れない(§9.2 の「同一 seq・同一バイト列のまま昇順」)
/// ・WS が切れてもこのオブジェクトは生き続ける(セッション状態は RAM に保持、§3/§10)。再接続後は
///   peer の ACK を受け取るまで新規 DATA を送らず ring buffer から go-back-N する(§9.2 MUST)。
///   ACK は AckPeriodMs で周期的に必ず送るのでゲートがデッドロックすることはない。
/// </summary>
public sealed class SecureSession : IAsyncDisposable
{
    public enum Role { Initiator, Responder }

    private enum State { New, Handshaking, Established, Closed }

    // ---- 不変 ---
    private readonly byte[] _agentId;      // 期待する agentId(両端で完全一致必須 §8)
    private readonly byte[] _sharedK;
    private readonly ChannelParams _p;
    private readonly Role _role;
    private readonly object _sync = new();

    // ---- エンドポイントへのコールバック ----
    /// <summary>復号された USI 行(UTF-8、改行なし)。</summary>
    public event Action<string>? LineReceived;
    /// <summary>セッション終了。CH_CLOSE の reason か、ローカル検出の理由文字列。</summary>
    public event Action<string>? ClosedByPeer;
    /// <summary>peer 応答の有無推移(RemoteAgent の parking 判定に使う)。</summary>
    public event Action<bool>? PeerLivenessChanged;
    /// <summary>CTL_* の平文通知。非信頼・ログ専用(§5.1)。</summary>
    public event Action<string, string>? ControlNotice;
    /// <summary>(Responder 用) HS_INIT 受信。エンジン起動を依頼する。完了報告は RespondHandshakeAsync。</summary>
    public event Action<string>? HandshakeRequested;
    /// <summary>Established 遷移の通知(この瞬間以降 SendLine が本送になる)。エンドポイント側で boot 出力の RELIABLE flush に使う。</summary>
    public event Action? Established;

    // ---- transport(接続の入れ替わりに耐える)----
    private Func<byte[], CancellationToken, Task>? _send;
    private Func<ushort, string, Task>? _closeTransport;

    // ---- 送信キュー単一ポンプ ----
    private readonly Channel<byte[]> _tx = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();

    // ---- セッション状態(_sync で保護)----
    private State _state = State.New;
    private byte[]? _sessionId;                     // 16B。Initiator が生成 / Responder は HS_INIT から受領
    private bool _sessionStarted;                   // HS を開始/受領済み(再接続で HS を再送してはいけない)
    private long _hsDeadlineMs;                     // Handshaking の期限 (§12 handshakeTimeoutMs)
    private byte[]? _hsInitBodyRaw, _hsRespBodyRaw, _transcriptT;
    private byte[]? _kSend, _kRecv;                 // role に応じて kInit/kResp を割り当て
    private bool _sentAuth, _recvPeerAuthOk;

    // send side(established 以降)
    private long _sendRel, _sendLossy;              // 最後に使った seq(AUTH の 0 は予約、AEAD は 1 から §6)
    /// <summary>未 ack の RELIABLE フレーム全部(DATA/ACK/PING/PONG/CH_CLOSE)。共有 seq を消費する以上、
    /// 制御フレームも ring に載せないと go-back-N で永久の空洞が残る(§9.2)。昇順不変。</summary>
    private readonly LinkedList<(ulong Seq, byte[] Frame)> _ring = new();
    private long _ringBytes;
    private ulong _peerAckR, _peerAckL;             // peer が連続受信済みの、我方のストリーム別最大 seq
    private int _rtoAttempt;
    private long _lastSendProgressMs;
    private bool _gatedForReconnect;                // 再接続後 ACK 受信まで新規 DATA を止める(§9.2)
    private bool _peerPresent = true;               // CTL_CH_OPENED/CLOSED ヒントで追う GUI の在席(parking §9.3)。不在中は再送/死活のエスカレーションを止める

    // recv side(established 以降)
    private ulong _expectRel = 1, _expectLossy = 1;
    private long _stallSinceMs = -1;
    private bool _ackDirty;                         // 受信があったので ACK を返すべき
    private long _lastAckSentMs, _lastRecvMs, _lastPingSentMs = -1;
    private bool _awaitingPong;

    /// <summary>確立前・再接続ゲート中に待避された送信行(Proxy が usi/setoption を即送るため)。</summary>
    private readonly Queue<(string Line, StreamKind Kind)> _preEstablishedOutbox = new();

    private static long NowMs => Environment.TickCount64;

    public SecureSession(byte[] agentIdUtf8, byte[] sharedKeyK, ChannelParams p, Role role)
    {
        _agentId = agentIdUtf8;
        _sharedK = sharedKeyK;
        _p = p;
        _role = role;
        _ = PumpAsync();
        _ = TimerLoopAsync();
    }

    public bool IsEstablished { get { lock (_sync) return _state == State.Established; } }
    public bool IsClosed { get { lock (_sync) return _state == State.Closed; } }
    /// <summary>RELIABLE の未 ack・待避がすべて消えたこと(quit 送信後、WS を閉じる前に確認する §9.2 MUST)。</summary>
    public bool SendDrained { get { lock (_sync) return _ring.Count == 0 && _preEstablishedOutbox.Count == 0; } }
    public bool HandshakeStarted { get { lock (_sync) return _sessionStarted; } }
    public byte[]? SessionId { get { lock (_sync) return _sessionId; } }
    /// <summary>Responder のみ: HS_INIT で要求されたエンジン id。</summary>
    public string? EngineRequested { get; private set; }

    // ================= transport 接続管理 =================

    /// <summary>新しい WS(または再接続)をアタッチ。再接続時は ring buffer の再送が peer の ACK 受信後に始まる。</summary>
    public void AttachTransport(Func<byte[], CancellationToken, Task> send, Func<ushort, string, Task> closeTransport)
    {
        lock (_sync)
        {
            _send = send;
            _closeTransport = closeTransport;
            if (_state == State.Established) _gatedForReconnect = true; // §9.2。ring が空でもゲートして順序保証を単純化する
        }
        RaiseLiveness(true);
    }

    /// <summary>WS 切断検知。セッション状態は保持したまま liveness=false を伝える(parking 開始)。
    /// lostSend を渡すと「その transport が現役のときだけ」無効化する(再接続後に旧 transport の失敗で新 transport を殺さない)。</summary>
    public void NotifyTransportLost(Func<byte[], CancellationToken, Task>? lostSend = null)
    {
        lock (_sync)
        {
            if (lostSend is not null && !ReferenceEquals(_send, lostSend)) return;
            _send = null;
        }
        RaiseLiveness(false);
    }

    private void RaiseLiveness(bool alive)
    {
        try { PeerLivenessChanged?.Invoke(alive); } catch { /* endpoint 側の例外でプロトコルを止めない */ }
    }

    // ================= ハンドシェイク (§6) =================

    /// <summary>Initiator: HS_INIT フレームを組み立てて返す(送信は Attach 済み transport に委ねる)。1 セッションで 1 回だけ。</summary>
    public byte[] BuildHandshakeStart(string engineId)
    {
        lock (_sync)
        {
            if (_role != Role.Initiator) throw new InvalidOperationException("only initiator starts handshake");
            if (_sessionStarted) throw new InvalidOperationException("handshake already started; reconnect must NOT re-handshake (§10/§11 v4.3)");

            _sessionId = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
            var body = JsonWire.HsInit(Wire.Version, _sessionId, engineId);
            _hsInitBodyRaw = body;
            _sessionStarted = true;
            _state = State.Handshaking;
            _hsDeadlineMs = NowMs + _p.HandshakeTimeoutMs;

            return Wire.BuildFrame(_agentId, _sessionId, FrameType.HsInit, StreamKind.Reliable, 0, body);
        }
    }

    /// <summary>Responder: エンジン起動完了(または拒否)後に HS_RESP(+ok なら AUTH)を送る。</summary>
    public void RespondHandshake(bool ok, string? err)
    {
        lock (_sync)
        {
            if (_role != Role.Responder || _state != State.Handshaking) throw new InvalidOperationException("not waiting to respond");

            if (!ok)
            {
                // 拒否は平文のまま(§6 v4.3。偽造は VPS が自ら切断するのと等価で §2 が許容)
                var errBody = JsonWire.HsRespErr(Wire.Version, _sessionId!, err ?? "REJECTED");
                _state = State.Closed;
                EnqueueTx(Wire.BuildFrame(_agentId, _sessionId!, FrameType.HsResp, StreamKind.Reliable, 0, errBody));
                return;
            }

            var nonceE = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
            var body = JsonWire.HsRespOk(Wire.Version, _sessionId!, nonceE);
            _hsRespBodyRaw = body; // 自分の生成バイト列も T に使う(§6 step4)
            DeriveAndPrepareKeysLocked();

            EnqueueTx(Wire.BuildFrame(_agentId, _sessionId!, FrameType.HsResp, StreamKind.Reliable, 0, body));
            WriteAuthFrameLocked();
        }
    }

    private void WriteAuthFrameLocked()
    {
        // AUTH: AEAD(空 pt)、seq=0、nonce 全ゼロ、aad="HS"||header||T (§7)
        var header = Wire.BuildFrame(_agentId, _sessionId!, FrameType.Auth, StreamKind.Reliable, 0, null);
        var body = Aead.Seal(_kSend!, FrameType.Auth, streamTag: 0, seq: 0, header, JsonWire.EmptyPt(), _transcriptT!);
        var frame = new byte[header.Length + body.Length];
        header.CopyTo(frame, 0);
        body.CopyTo(frame, header.Length);
        EnqueueTx(frame);
        _sentAuth = true;
    }

    private void DeriveAndPrepareKeysLocked()
    {
        var nonceE = JsonWire.ParseHsResp(_hsRespBodyRaw!)?.NonceE ?? throw new ProtocolViolation("HS_RESP without nonceE");
        var (kInit, kResp) = Aead.DeriveKeys(_sharedK, _sessionId!, nonceE);
        (_kSend, _kRecv) = _role == Role.Initiator ? (kInit, kResp) : (kResp, kInit);
        _transcriptT = Aead.TranscriptHash(_hsInitBodyRaw!, _hsRespBodyRaw!);
    }

    // ================= 受信ディスパッチ (§8) =================

    /// <summary>WS で受け取った完全メッセージ 1 通を処理する。ProtocolViolation は呼び出し側で close(code)。</summary>
    public Task HandleFrameAsync(byte[] wsMessage)
    {
        if (!Wire.TrySplit(wsMessage, out var h, out var body)) throw new ProtocolViolation("bad header", Wire.CloseCode.BadFrame);

        if (h!.Version != Wire.Version || !h.AgentId.AsSpan().SequenceEqual(_agentId))
            throw new ProtocolViolation($"ver/agentId mismatch: ver={h.Version} agent={JsonWire.B64(h.AgentId)}", Wire.CloseCode.BadFrame);

        lock (_sync) _lastRecvMs = NowMs; // 何を reception しても対向の生存証明(ping 応答を兼ねる §12)

        switch (h.Type)
        {
            case FrameType.CtlEngineId:
            case FrameType.CtlChOpened:
            case FrameType.CtlChClosed:
                RaiseControl(h.Type.ToString(), body.Length == 0 ? "" : Encoding.UTF8.GetString(body));
                break;

            case FrameType.CtlErr:
                RaiseControl("CTL_ERR", ParseCtlErrSafe(body) ?? "?");
                break;

            case FrameType.HsInit:
                OnHsInit(h, body);
                break;

            case FrameType.HsResp:
                OnHsResp(h, body);
                break;

            case FrameType.Auth:
                OnAuth(h, body);
                break;

            default: // AEAD データ系 (DATA/ACK/CH_CLOSE/PING/PONG) → §8 default 節
                OnEstablishedFrame(h, body);
                break;
        }
        return Task.CompletedTask;
    }

    private void RaiseControl(string code, string detail)
    {
        try { ControlNotice?.Invoke(code, detail); } catch { /* noop */ }
    }

    private static string? ParseCtlErrSafe(byte[] body)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("code", out var c) ? c.GetString() : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private void OnHsInit(FrameHeader h, byte[] body)
    {
        lock (_sync)
        {
            if (_role != Role.Responder) throw new ProtocolViolation("HS_INIT to initiator", Wire.CloseCode.PolicyViolation);
            if (_state is State.Established or State.Closed) throw new ProtocolViolation("duplicate HS after Established (§8)", Wire.CloseCode.PolicyViolation);

            var msg = JsonWire.ParseHsInit(body) ?? throw new ProtocolViolation("bad HS_INIT body", Wire.CloseCode.BadFrame);
            if (msg.Ver != Wire.Version) throw new ProtocolViolation($"HS_INIT ver={msg.Ver}", Wire.CloseCode.BadFrame);

            _sessionId = msg.SessionId;
            _hsInitBodyRaw = body.ToArray(); // T は受信生バイトから計算 (§6 step4)
            EngineRequested = msg.Engine;
            if (_state == State.New) { _state = State.Handshaking; _sessionStarted = true; _hsDeadlineMs = NowMs + _p.HandshakeTimeoutMs; }
        }
        try { HandshakeRequested?.Invoke(EngineRequested!); } catch { /* 起動側は RespondHandshake で返す責務 */ }
    }

    private void OnHsResp(FrameHeader h, byte[] body)
    {
        lock (_sync)
        {
            if (_role != Role.Initiator || _state != State.Handshaking) throw new ProtocolViolation("unexpected HS_RESP", Wire.CloseCode.PolicyViolation);
            var msg = JsonWire.ParseHsResp(body) ?? throw new ProtocolViolation("bad HS_RESP body", Wire.CloseCode.BadFrame);

            if (!msg.Ok)
            {
                _state = State.Closed;
                FailClosed($"rejected: {msg.Err}"); // NO_CAPACITY 等。平文通知のまま (§6 v4.3)
                return;
            }

            _hsRespBodyRaw = body.ToArray();
            DeriveAndPrepareKeysLocked();
            WriteAuthFrameLocked();
        }
    }

    private void OnAuth(FrameHeader h, byte[] body)
    {
        lock (_sync)
        {
            if (_state == State.Established) throw new ProtocolViolation("AUTH while Established (§8 v4.3)", Wire.CloseCode.PolicyViolation);
            if (_kRecv is null || _transcriptT is null) throw new ProtocolViolation("AUTH before keys", Wire.CloseCode.PolicyViolation);

            try { Aead.Open(_kRecv, FrameType.Auth, streamTag: 0, seq: 0, h.RawBytes, body, _transcriptT); }
            catch (System.Security.Cryptography.CryptographicException) { throw new ProtocolViolation("AUTH tag mismatch", Wire.CloseCode.PolicyViolation); } // AUTH 失敗=即 close(1008) §6

            _recvPeerAuthOk = true;
            if (_sentAuth && _recvPeerAuthOk) BecomeEstablishedLocked(); // 双方の AUTH 送出+検証成功で Established(§6 step6)
        }
    }

    private void BecomeEstablishedLocked()
    {
        _state = State.Established;
        var now = NowMs;
        _lastRecvMs = _lastSendProgressMs = now;

        // 確立前に待避された送信行を順序どおり送出
        while (_preEstablishedOutbox.Count > 0)
        {
            var (line, kind) = _preEstablishedOutbox.Dequeue();
            SendLineLocked(line, kind);
        }

        EnqueueTx(BuildAckFrameLocked()); // 即 ACK で対向の再接続ゲートを解放する用意を示す

        try { Established?.Invoke(); } catch { /* endpoint 側の例外でプロトコルを止めない */ }
    }

    // ---- AEAD データ受信 (§8 default 節) ----

    private void OnEstablishedFrame(FrameHeader h, byte[] body)
    {
        lock (_sync)
        {
            if (_state == State.Closed) return;
            if (_state != State.Established) throw new ProtocolViolation("AEAD frame before Established (§6)", Wire.CloseCode.PolicyViolation);

            var stream = h.Stream;
            ulong expected = stream == StreamKind.Reliable ? _expectRel : _expectLossy;

            if (h.Seq < expected) return; // 重複: 再送で正常に発生。黙って破棄 (§8)。タグ不一致=切断と混同しないこと

            if (h.Seq > expected && stream == StreamKind.Reliable)
            {
                // RELIABLE の空洞 → 受理せず ACK を返し続けて再送を待つ(§9.2 stall)。即時致命ではない
                _stallSinceMs = _stallSinceMs < 0 ? NowMs : _stallSinceMs;
                _ackDirty = true;
                return;
            }

            byte[] plain;
            try { plain = Aead.Open(_kRecv!, h.Type, h.StreamTag, h.Seq, h.RawBytes, body); }
            catch (System.Security.Cryptography.CryptographicException) { throw new ProtocolViolation("AEAD tag mismatch", Wire.CloseCode.Tampered); } // 即 close(1002)、平文ログなし (§7)

            if (stream == StreamKind.Reliable) _expectRel = h.Seq + 1;
            else _expectLossy = Math.Max(_expectLossy, h.Seq + 1); // LOSSY のジャンプは gap 許容。フレーム自体は配送してよい(§9.1)

            if (stream == StreamKind.Reliable && _stallSinceMs >= 0) _stallSinceMs = -1;
            if (h.Type is FrameType.Data or FrameType.Ping) _ackDirty = true; // ACK を返す対象

            DeliverLocked(h.Type, plain);
        }
    }

    private void DeliverLocked(FrameType type, byte[] pt)
    {
        switch (type)
        {
            case FrameType.Data:
                try { LineReceived?.Invoke(Encoding.UTF8.GetString(pt)); } catch { /* endpoint 側の例外は無視 */ }
                break;

            case FrameType.Ack:
                var ack = JsonWire.ParseAck(pt);
                if (ack is null) return;
                bool progress = false;
                if (ack.AckR > _peerAckR) { _peerAckR = ack.AckR; progress = true; }
                if (ack.AckL > _peerAckL) _peerAckL = ack.AckL;

                if (_gatedForReconnect) ReleaseGateLocked(); // 再接続ゲート: peer の ACK を受けたら再送してよい(§9.2)
                if (progress) { _rtoAttempt = 0; _lastSendProgressMs = NowMs; FreeRingLocked(); }
                break;

            case FrameType.ChClose:
                var reason = JsonWire.ParseReason(pt) ?? "CLOSED";
                _state = State.Closed;
                FailClosed($"peer CH_CLOSE: {reason}");
                break;

            case FrameType.Ping: // §5.1 v4.3: PING は空 pt。ACK で応答する(専用 PONG も許容だが ACK に同梱しない)
                EnqueueTx(BuildAeadFrameLocked(FrameType.Pong, StreamKind.Reliable, JsonWire.EmptyPt()));
                break;

            case FrameType.Pong:
                _awaitingPong = false;
                break;
        }
    }

    /// <summary>再接続ゲート解除: ring の未 ack を go-back-N で昇順再送(§9.2 MUST「同一 seq・同一バイト列」)。
    /// ゲート中に待避した新規行は再送の**後ろ**に流して順序を守る。</summary>
    private void ReleaseGateLocked()
    {
        _gatedForReconnect = false;
        foreach (var node in _ring) if (node.Seq > _peerAckR) EnqueueTx(node.Frame);
        while (_preEstablishedOutbox.Count > 0)
        {
            var (line, kind) = _preEstablishedOutbox.Dequeue();
            SendLineLocked(line, kind);
        }
    }

    /// <summary>
    /// CTL_CH_OPENED / CH_CLOSED ヒント(§5.1 非信頼)を peer の在席に反映する parking 制御。
    /// GUI が消ている間に生成された bestmove を RTO エスカレーションで殺さないため、不在中は
    /// go-back-N 再送・ping/pong 切断・gap 判定を一時的に保留する(§10 障害マトリクス「スリープ→parking で無傷」)。
    /// 復帰時は未 ack をすぐ再送できるよう RTO ベースラインを戻す。
    /// </summary>
    public void SetPeerPresent(bool present)
    {
        lock (_sync)
        {
            if (_peerPresent == present) return;
            _peerPresent = present;

            if (!present || _state != State.Established) return;

            // 復帰: CH_OPENED は「対向の WS が生きた」という relay の宣言。gate で待ち続ける必要はない
            if (_gatedForReconnect) ReleaseGateLocked();
            _rtoAttempt = 0;
            _lastSendProgressMs = NowMs - _p.RtoBaseMs; // 次の tick で ring 再送が走る
            _awaitingPong = false;                       // pong 待ちをやり直す(切れている間に ping を投げても無駄だった)
        }
    }

    // ================= 送信 (§9) =================

    /// <summary>USI 行を送る。確立前は待避し、Established で順序どおり flush。</summary>
    public void SendLine(string line, StreamKind kind)
    {
        lock (_sync)
        {
            if (_state == State.Closed) return;
            if (_state != State.Established || _gatedForReconnect)
            {
                // 再接続ゲート中は新規 DATA を混ぜない(MUST)。ring に載せず待避し、ACK 後に後から流れる(順序は rel 側のみ保証)
                _preEstablishedOutbox.Enqueue((line, kind));
                return;
            }
            SendLineLocked(line, kind);
        }
    }

    private void SendLineLocked(string line, StreamKind kind)
    {
        var pt = Encoding.UTF8.GetBytes(line);
        EnqueueTx(BuildAeadFrameLocked(FrameType.Data, kind, pt));
    }

    /// <summary>AEAD フレームを組み立てて返す。RELIABLE は DATA/ACK/PING/PONG/CH_CLOSE を問わず全部 ring に載せる:
    /// 共有 seq を消費するフレームはリンク消失で消えると peer 側に永久の空洞(stall)になるため、
    /// go-back-N で再送できる状態が必須(§9.2)。制御フレームを差し替え式にするとスキップした seq が復元できない。</summary>
    private byte[] BuildAeadFrameLocked(FrameType type, StreamKind kind, byte[] pt)
    {
        ulong seq = (ulong)(kind == StreamKind.Reliable ? ++_sendRel : ++_sendLossy);
        var header = Wire.BuildFrame(_agentId, _sessionId!, type, kind, seq, null);
        var body = Aead.Seal(_kSend!, type, (int)kind, seq, header, pt);

        var frame = new byte[header.Length + body.Length];
        header.CopyTo(frame, 0);
        body.CopyTo(frame, header.Length);

        if (kind == StreamKind.Reliable) PushRingLocked(seq, frame);
        return frame;
    }

    private void PushRingLocked(ulong seq, byte[] frame)
    {
        _ring.AddLast((seq, frame));
        _ringBytes += frame.Length;
        FreeRingLocked();
        // 上限超過: ack 済み解放でも収まらない = §9.1 の分類前提を壊した異常系。回復不能として落とす
        if (_ring.Count > _p.RingBufferFrames || _ringBytes > _p.RingBufferBytes)
            throw new ProtocolViolation("reliable ring overflow", Wire.CloseCode.Tampered);
    }

    private void FreeRingLocked()
    {
        while (_ring.First is not null && _ring.First.Value.Seq <= _peerAckR)
        {
            _ringBytes -= _ring.First.Value.Frame.Length;
            _ring.RemoveFirst();
        }
    }

    /// <summary>CH_CLOSE を best-effort で送ってからセッションを閉じる。</summary>
    public async Task CloseAsync(string reason, ushort wsCloseCode)
    {
        lock (_sync)
        {
            if (_state == State.Closed) return;
            _state = State.Closed;
            // 鍵が揃う前(HS 途中)は CH_CLOSE を組めない。送れるときだけ best-effort
            if (_kSend is not null && _sessionId is not null)
                try { EnqueueTx(BuildAeadFrameLocked(FrameType.ChClose, StreamKind.Reliable, JsonWire.ChClose(reason))); } catch (ProtocolViolation) { /* ring 超過時など、送れなければ諦める */ }
        }

        await Task.Delay(250).ConfigureAwait(false); // pump が CH_CLOSE を流し切るのを待つだけ
        Func<ushort, string, Task>? closer; lock (_sync) closer = _closeTransport;
        if (closer is not null) { try { await closer(wsCloseCode, reason).ConfigureAwait(false); } catch { /* 相手が死んでいるのは正常 */ } }
    }

    // ================= タイマー (§9/§12) =================

    private async Task TimerLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false)) Tick();
        }
        catch (OperationCanceledException) { /* shutdown */ }
    }

    private void Tick()
    {
        List<byte[]>? outq = null; // ロック外で enqueue するために一旦受ける(ロック保持中に await/Channel 呼びをしない)
        string? failWhy = null;
        ushort failCode = Wire.CloseCode.PolicyViolation;

        lock (_sync)
        {
            if (_state == State.Closed) return;
            var now = NowMs;

            if (_state == State.Handshaking && _sessionStarted && now >= _hsDeadlineMs)
                goto fail_hs_timeout;

            if (_state != State.Established || _send is null) return;

            // ---- ACK 送出(受信更新は coalesce、無通信でも AckPeriodMs で定期。§9.2「最低 RTT に 1 回」)。
            // peer 不在(parking)中は新規フレームを生成しない:ring に載ると seq を消費し続けるうえ中継先がなく、
            // 復帰時に累積した ACK の間が空洞になって go-back-N が壊れる。復帰後最初の受信で coalesce ACK が飛ぶ
            bool wantAck = _peerPresent &&
                ((_ackDirty && now - _lastAckSentMs >= _p.AckCoalesceMs) || (now - _lastAckSentMs >= _p.AckPeriodMs));

            // ---- RELIABLE 空洞(stall)の促進と最終エスカレーション (§9.2)----
            if (_stallSinceMs >= 0)
            {
                if (_peerPresent && now - _lastAckSentMs >= _p.StallRetriggerMs) wantAck = true;
                // 対向が再送を止め、しかも通信自体が生きている場合にのみ切断(単なる切断中は RTO/再接続に任せる)。
                // peer 不在(parking)中は空洞の原因がリンク消失なのでエスカレーションしない(§9.3)
                if (_peerPresent && _send is not null && now - _stallSinceMs > _p.GapUnrecoverableMs && now - _lastRecvMs < _p.GapUnrecoverableMs / 2)
                    goto fail_gap;
            }

            if (wantAck) { outq ??= []; outq.Add(BuildAckFrameLocked()); }

            // ---- RTO → go-back-N (§9.2)。peer 不在中は ring を保持するだけで再送しない(parking §9.3。CH_OPENED で再開)----
            if (_peerPresent && _ring.Count > 0 && now - _lastSendProgressMs >= _p.BackoffMs(_rtoAttempt))
            {
                _rtoAttempt++;
                if (_rtoAttempt > _p.RetryMaxAttempts) goto fail_retry;

                outq ??= [];
                foreach (var node in _ring) if (node.Seq > _peerAckR) outq.Add(node.Frame); // 昇順。同一 seq・同一バイト列のまま(MUST)
                _lastSendProgressMs = now;
            }

            // ---- アプリ層死活監視 (§12 pingIdleMs / pongTimeoutMs)。peer 不在が確定している間は投げてもしょーがないし、
            // pong 切れでセッションを殺してはいけない(parking。§10 マトリクスの「スリープ→無傷」の根拠)----
            if (_peerPresent && now - _lastRecvMs >= _p.PingIdleMs)
            {
                if (!_awaitingPong)
                {
                    outq ??= [];
                    outq.Add(BuildAeadFrameLocked(FrameType.Ping, StreamKind.Reliable, JsonWire.EmptyPt()));
                    _awaitingPong = true;
                    _lastPingSentMs = now;
                }
                else if (now - _lastPingSentMs >= _p.PongTimeoutMs) goto fail_peer_dead;
            }

            goto send;

        fail_hs_timeout:
            failWhy = "handshake timeout"; failCode = Wire.CloseCode.PolicyViolation; goto do_fail;
        fail_gap:
            failWhy = "GAP_UNRECOVERABLE"; failCode = Wire.CloseCode.Tampered; goto do_fail;
        fail_retry:
            failWhy = "RETRY_EXHAUSTED"; failCode = Wire.CloseCode.Tampered; goto do_fail;
        fail_peer_dead:
            failWhy = "PEER_DEAD(ping timeout)"; failCode = Wire.CloseCode.PolicyViolation; goto do_fail;

        do_fail:
            _state = State.Closed;
            // 確立後の失敗は理由を CH_CLOSE で(best-effort)通知してから閉じる(§9.2 RETRY_EXHAUSTED など)
            if (_kSend is not null && failWhy != "handshake timeout")
                try { outq ??= []; outq.Add(BuildAeadFrameLocked(FrameType.ChClose, StreamKind.Reliable, JsonWire.ChClose(failWhy!))); } catch (ProtocolViolation) { /* ring 超過時は諦める */ }

        send: ;
        }

        if (outq is not null) foreach (var f in outq) EnqueueTx(f);
        if (failWhy is not null) FailClosed(failWhy, failCode); // イベント経由で endpoint が transport を閉じる
    }

    private byte[] BuildAckFrameLocked()
    {
        _ackDirty = false; // この ACK で最新の受信状態を伝える
        var pt = JsonWire.Ack(_expectRel - 1, _expectLossy <= 1 ? 0 : _expectLossy - 1); // cumulative: 連続受信済み最大 seq
        var frame = BuildAeadFrameLocked(FrameType.Ack, StreamKind.Reliable, pt);
        _lastAckSentMs = NowMs;
        return frame;
    }

    private void FailClosed(string why, ushort code = Wire.CloseCode.PolicyViolation)
    {
        try { ClosedByPeer?.Invoke(why); } catch { /* endpoint 側の例外は無視 */ }
        _ = code; // close code はイベントを受けた側が CloseAsync/transport で使う
    }

    // ================= 送出ポンプ =================

    private void EnqueueTx(byte[] frame) => _tx.Writer.TryWrite(frame);

    private async Task PumpAsync()
    {
        try
        {
            await foreach (var frame in _tx.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                Func<byte[], CancellationToken, Task>? send; lock (_sync) send = _send;
                if (send is null) continue; // transport なし: RELIABLE は ring に残っているので再接続時に再送/再生成

                try { await send(frame, _cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                catch { NotifyTransportLost(send); } // 送信失敗 = その transport が死んだ。新しい Attach を待つ
            }
        }
        catch (OperationCanceledException) { /* normal */ }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _tx.Writer.TryComplete();
        await Task.CompletedTask;
    }
}
