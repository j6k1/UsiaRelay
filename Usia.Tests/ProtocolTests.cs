using System.Collections.Concurrent;
using System.Text;
using Usia.Shared;
using Xunit;

// SecureSession の HandleFrameAsync/DisposeAsync は同期実装(常に完了済み Task を返す)のため、
// ここで待つ GetAwaiter().GetResult() にデッドロック余地はない(analyzer は非同期を強制しない)
#pragma warning disable xUnit1031

namespace Usia.Tests;

/// <summary>
/// SecureSession を両端から直接駆動する in-memory スイート(§16-2〜8)。
/// 「WS」はテストが所有するキューで、ドロップ/改ざん/切断を任意に仕込める。
/// 実装のタイマーは実際に走るため、待ち条件は pump + polling で確認する(タイムアウト失敗 = 仕様違反)。
/// </summary>
internal sealed class FakePeer : IDisposable
{
    public static readonly byte[] Key32 = Enumerable.Range(0, 32).Select(i => (byte)(i * 7 + 1)).ToArray();
    public const string Agent = "home-shogi-01";

    public readonly SecureSession Init, Resp;
    private readonly ConcurrentQueue<byte[]> _toResp = new(), _toInit = new();

    // 現役 transport の closure(identity guard の検証対象。再接続ごとに別インスタンスにする)
    private Func<byte[], CancellationToken, Task> _sendInit = null!, _sendResp = null!;

    /// <summary>true を返すとそのフレームを捨てる(テスト側でキャプチャして再利用できる)。</summary>
    public Func<byte[], bool>? DropInitToResp, DropRespToInit;

    /// <summary>送信された全フレームの写し(解析用。AUTH 探索など)。delivery は Pump/タイマーから走るため concurrent な List で受ける</summary>
    public readonly ConcurrentQueue<byte[]> WireInitQ = [], WireRespQ = [];
    public IEnumerable<byte[]> WireInit => WireInitQ;
    public IEnumerable<byte[]> WireResp => WireRespQ;

    // イベント受信箱(delivery は Pump 呼び出しスレッドで発生する。並行テストはしないので素の List)
    public readonly List<string> InitGot = [], RespGot = [];
    public readonly List<string> InitClosed = [], RespClosed = [];

    public FakePeer(ChannelParams? p = null, string agent = Agent)
    {
        var agentBytes = Encoding.UTF8.GetBytes(agent);

        Init = new SecureSession(agentBytes, Key32, p ?? FastParams(), SecureSession.Role.Initiator);
        Resp = new SecureSession(agentBytes, Key32, p ?? FastParams(), SecureSession.Role.Responder);

        Init.LineReceived += s => InitGot.Add(s);
        Resp.LineReceived += s => RespGot.Add(s);
        Init.ClosedByPeer += s => InitClosed.Add(s);
        Resp.ClosedByPeer += s => RespClosed.Add(s);

        AttachFreshTransports(); // transport 常時アタッチ(ハンドシェイク前から Proxy が接続済みであるのと同じ形)
    }

    /// <summary>タイマー干渉を排した高速パラメータ。gap/ping のエスカレーションは個別テストで有効化する。</summary>
    public static ChannelParams FastParams() => new()
    {
        RtoBaseMs = 60,
        StallRetriggerMs = 120,
        GapUnrecoverableMs = 80_000,      // gap テスト以外は発火させない
        PingIdleMs = 3_600_000,           // PING はノイズになるので既定で無効化(別テスト)
        AckCoalesceMs = 10,
        AckPeriodMs = 200,
    };

    private void AttachFreshTransports()
    {
        _sendInit = (f, _) => { WireInitQ.Enqueue(f); if (!(DropInitToResp?.Invoke(f) ?? false)) _toResp.Enqueue(f); return Task.CompletedTask; };
        _sendResp = (f, _) => { WireRespQ.Enqueue(f); if (!(DropRespToInit?.Invoke(f) ?? false)) _toInit.Enqueue(f); return Task.CompletedTask; };

        Init.AttachTransport(_sendInit, (_, _) => Task.CompletedTask);
        Resp.AttachTransport(_sendResp, (_, _) => Task.CompletedTask);
    }

    /// <summary>WS 強制切断。セッション状態は RAM に保持されたまま liveness だけ落ちる(§3)。</summary>
    public void Disconnect()
    {
        Init.NotifyTransportLost(_sendInit);
        Resp.NotifyTransportLost(_sendResp);
    }

    /// <summary>再接続の模擬:新しい closure(=新 WS)を貼り直す。旧 identity の Notify は現役 transport を殺さないこともここで踏検できる。</summary>
    public void Reconnect()
    {
        var (oldInit, oldResp) = (_sendInit, _sendResp);
        AttachFreshTransports();
        // 旧 transport の失敗通知が後から届くシミュレーション:identity guard で無視されること
        Init.NotifyTransportLost(oldInit);
        Resp.NotifyTransportLost(oldResp);
    }

    /// <summary>双方向を空になるまで配送。ProtocolViolation は実エンドポイント同様呼び出し側へ(=close 相当)。</summary>
    public int Pump()
    {
        int n = 0;
        while (true)
        {
            var work = false;
            while (_toResp.TryDequeue(out var f)) { Resp.HandleFrameAsync(f).GetAwaiter().GetResult(); n++; work = true; }
            while (_toInit.TryDequeue(out var f)) { Init.HandleFrameAsync(f).GetAwaiter().GetResult(); n++; work = true; }
            if (!work) return n;
        }
    }

    /// <summary>cond 成立まで pump + sleep を繰り返す。失敗なら false(テスト側で Assert)。</summary>
    public bool DeliverUntil(Func<bool> cond, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            try { Pump(); } catch (ProtocolViolation) { /* タイマー経由の違反は状態を見て判定する */ }
            if (cond()) return true;
            Thread.Sleep(15);
        }
        return cond();
    }

    public void Establish()
    {
        var hs = Init.BuildHandshakeStart("gyo");
        Resp.HandleFrameAsync(hs).GetAwaiter().GetResult();   // EngineRequested 確定 + Handshaking
        Assert.Equal("gyo", Resp.EngineRequested);
        Resp.RespondHandshake(true, null);                    // HS_RESP + AUTH を送出キューへ
        Assert.True(DeliverUntil(() => Init.IsEstablished && Resp.IsEstablished), "handshake did not establish");
    }

    public void Dispose()
    {
        Init.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Resp.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    // ---- フレーム解析ヘルパ ----
    public static FrameHeader Header(byte[] frame)
    {
        Assert.True(Wire.TrySplit(frame, out var h, out _), "frame must parse");
        return h!;
    }

    public static bool IsReliableData(byte[] frame) => Header(frame).Type == FrameType.Data && Header(frame).IsReliable;
}

public class ProtocolTests
{
    [Fact]
    public void Handshake_Establishes_BothSides()
    {
        using var p = new FakePeer();
        p.Establish();

        Assert.NotNull(p.Init.SessionId);
        Assert.True(p.Init.SessionId!.AsSpan().SequenceEqual(p.Resp.SessionId!));   // Initiator 生成の sessionId で一致

        // SendDrained はここでは検証しない:§9.2 の AckPeriodMs 生存確認により、常時 1 通の未 ack ACK が
        // 双方を往復している(=drain しきらないのが正常)。確立の実証は実データの往復でやる
        p.Init.SendLine("isready", StreamKind.Reliable);
        Assert.True(p.DeliverUntil(() => p.RespGot.Contains("isready")), "first DATA after establish did not deliver");
    }

    [Fact]
    public void Tamper_BitFlip_Closes1002()   // §16-2:タグ改ざん → close(1002)。平文ログなし(v.Message に pt は出ない)
    {
        using var p = new FakePeer();
        p.Establish();

        byte[]? sent = null;
        p.DropInitToResp = f => { if (FakePeer.IsReliableData(f)) { sent = f; return true; } return false; };
        p.Init.SendLine("go btime 3000", StreamKind.Reliable);
        Assert.True(p.DeliverUntil(() => sent is not null), "reliable DATA never reached transport");   // 送信ポンプは非同期

        var tampered = (byte[])sent!.Clone();
        tampered[^1] ^= 0x01;   // タグの 1 ビット反転

        var v = Assert.Throws<ProtocolViolation>(() => p.Resp.HandleFrameAsync(tampered).GetAwaiter().GetResult());
        Assert.Equal(Wire.CloseCode.Tampered, v.CloseCode);          // 1002
        Assert.DoesNotContain("go btime", v.Message);                // 平文が漏れていないこと
    }

    [Fact]
    public void DuplicateFrame_SilentlyIgnored()   // §16-3(逆行=無視)/§8「重複配信は安全」
    {
        using var p = new FakePeer();
        p.Establish();

        byte[]? sent = null;
        p.DropInitToResp = f => { if (FakePeer.IsReliableData(f)) { sent = f; return true; } return false; };
        p.Init.SendLine("position startpos moves 7g7f", StreamKind.Reliable);
        Assert.True(p.DeliverUntil(() => sent is not null), "reliable DATA never reached transport");   // 送信ポンプは非同期

        // wire で落とした 1 通目を手で届ける(=正常配送)。その複製を後から流しても黙って破棄されること
        p.DropInitToResp = null;
        p.Resp.HandleFrameAsync((byte[])sent!.Clone()).GetAwaiter().GetResult();
        Assert.Single(p.RespGot);

        p.Resp.HandleFrameAsync((byte[])sent!.Clone()).GetAwaiter().GetResult();   // seq < expected → 無視。例外なし
        p.Resp.HandleFrameAsync((byte[])sent!.Clone()).GetAwaiter().GetResult();
        Assert.Single(p.RespGot);                                                  // 二重着手しない (§9.2)
    }

    [Fact]
    public void ReliableGap_GoBackN_Recovers_InOrder_NoDupNoLoss()   // §16-3(jump=stall→再送)/§7(再接続再送の中核機構)
    {
        using var p = new FakePeer();
        p.Establish();

        // 注意:establish の ACK が RELIABLE seq を既に消費しているので「最初の DATA」は seq=1 とは限らない。
        // RTO で再送されてくる同じ seq は通す(=go-back-N 復旧そのものを検証する)ため、落下は最初の 1 回だけ
        byte[]? lostFrame = null;
        p.DropInitToResp = f =>
        {
            if (FakePeer.IsReliableData(f) && Volatile.Read(ref lostFrame) is null)
            {
                lostFrame = f;   // 最初の RELIABLE DATA だけ落として保持(後で重複配信用)
                return true;
            }
            return false;
        };

        p.Init.SendLine("ucinewgame", StreamKind.Reliable);                        // → dropout(初回のみ)
        p.Init.SendLine("position startpos moves 7g7f", StreamKind.Reliable);      // seq=2 → stall で受理されない
        p.Init.SendLine("go btime 3000", StreamKind.Reliable);                     // seq=3

        Assert.True(p.DeliverUntil(() => p.RespGot.Count == 3), "RTO go-back-N did not recover the gap");
        Assert.Equal(["ucinewgame", "position startpos moves 7g7f", "go btime 3000"], p.RespGot);   // 順序どおり・欠落なし

        var before = p.RespGot.Count;
        p.DropInitToResp = null;
        p.Resp.HandleFrameAsync(lostFrame!).GetAwaiter().GetResult();              // 落としたはずの seq=1 を後から重複投入
        Assert.Equal(before, p.RespGot.Count);                                     // dedupe で増えない
    }

    [Fact]
    public void GapUnrecoverable_EscalatesToClose()   // §16-3(gapUnrecoverableMs 超=切断)。通信が生きていることが条件の片側
    {
        using var p = new FakePeer(new ChannelParams
        {
            RtoBaseMs = 40, StallRetriggerMs = 80, GapUnrecoverableMs = 500,
            PingIdleMs = 3_600_000, AckCoalesceMs = 10, AckPeriodMs = 100,
        });
        p.Establish();

        // 最初の RELIABLE DATA の seq を捕捉し、その seq だけ**永久に**落とす。
        // 後続フレームは届くので peer 側には回復不能な空洞+通信生存 → gap エスカレーションの条件が揃う
        long lostSeq = -1;
        p.DropInitToResp = f =>
        {
            if (!FakePeer.IsReliableData(f)) return false;
            var seq = (long)FakePeer.Header(f).Seq;
            if (lostSeq < 0) lostSeq = seq;
            return seq == lostSeq;
        };
        p.Init.SendLine("ucinewgame", StreamKind.Reliable);                                   // 消える(以後の再送も全部落ちる)
        p.Init.SendLine("position startpos", StreamKind.Reliable);                            // 空洞を作る

        Assert.True(p.DeliverUntil(() => p.RespClosed.Any(s => s.Contains("GAP_UNRECOVERABLE")), 5000),
            "stall did not escalate to GAP_UNRECOVERABLE while transport alive");
        Assert.True(p.DeliverUntil(() => p.InitClosed.Any(s => s.Contains("GAP_UNRECOVERABLE")), 2000));   // CH_CLOSE が対向にも届く
    }

    [Fact]
    public void AuthFrameReplay_AfterEstablished_Rejected1008()   // §16-4/§6.5:AUTH を流用・Established 中の AUTH は重複ハンドシェイク扱い
    {
        using var p = new FakePeer();
        p.Establish();

        var authFrame = p.WireInit.First(f => FakePeer.Header(f).Type == FrameType.Auth);
        var v = Assert.Throws<ProtocolViolation>(() => p.Resp.HandleFrameAsync(authFrame).GetAwaiter().GetResult());
        Assert.Equal(Wire.CloseCode.PolicyViolation, v.CloseCode);   // close(1008)
    }

    [Fact]
    public void AeadBeforeEstablished_Rejected1008()   // §16-6:ハンドシェイク完了前の DATA/PING → 即切断
    {
        using var p = new FakePeer();   // ハンドシェイクしていない(New)

        var bogus = Wire.BuildFrame(Encoding.UTF8.GetBytes(FakePeer.Agent), new byte[Wire.SessionIdBytes],
            FrameType.Ping, StreamKind.Reliable, 1, new byte[40]);
        var v = Assert.Throws<ProtocolViolation>(() => p.Resp.HandleFrameAsync(bogus).GetAwaiter().GetResult());
        Assert.Equal(Wire.CloseCode.PolicyViolation, v.CloseCode);   // close(1008)
    }

    [Fact]
    public void CrossSession_Ciphertext_Rejected()   // §16-4:他セッションの暗号文を持ち込み → AAD/鍵バインドで拒否
    {
        using var a = new FakePeer();
        using var b = new FakePeer();   // 同一 K・同一 agentId。sessionId は別(Random)
        a.Establish();
        b.Establish();

        Assert.NotNull(a.Init.SessionId); Assert.NotNull(b.Init.SessionId);
        Assert.False(a.Init.SessionId!.AsSpan().SequenceEqual(b.Init.SessionId!));

        byte[]? sent = null;
        a.DropInitToResp = f => { if (FakePeer.IsReliableData(f)) { sent = f; return true; } return false; };
        a.Init.SendLine("go btime 1", StreamKind.Reliable);
        Assert.True(a.DeliverUntil(() => sent is not null), "reliable DATA never reached transport");   // 送信ポンプは非同期

        var v = Assert.Throws<ProtocolViolation>(() => b.Resp.HandleFrameAsync(sent!).GetAwaiter().GetResult());
        Assert.Equal(Wire.CloseCode.Tampered, v.CloseCode);   // セッションをまたいだフレームは復号不能 → 1002
    }

    [Fact]
    public void TransportLost_ThenReconnect_ResendsUnackedExactlyOnce()   // §16-7:強制切断→再接続で ring から同一 seq・順序どおり再送。bestmove 重複せず欠落せず
    {
        using var p = new FakePeer();
        p.Establish();

        p.Init.SendLine("ucinewgame", StreamKind.Reliable);
        Assert.True(p.DeliverUntil(() => p.RespGot.Count == 1));

        // ---- WS 強制切断(セッション状態は RAM に保持されたまま)----
        p.Disconnect();
        Assert.False(p.Init.IsClosed || p.Resp.IsClosed);

        p.Init.SendLine("position startpos moves 2g2f", StreamKind.Reliable);   // 切断中に溜める → ring に残る
        p.Init.SendLine("go btime 3000", StreamKind.Reliable);                  // (tx pump は transport なしで捨てるが ring が保持)

        // ---- 再接続:新しい transport に貼り替え。peer の ACK まで新規 DATA を混ぜず ring から go-back-N ----
        p.Reconnect();

        Assert.True(p.DeliverUntil(() => p.RespGot.Count == 3, 5000), "reconnect did not flush the ring in order");
        Assert.Equal(["ucinewgame", "position startpos moves 2g2f", "go btime 3000"], p.RespGot);   // 順序どおり・欠落なし
        Assert.Equal(p.RespGot.Count, p.RespGot.Distinct().Count());                                 // 重複なし
    }

    [Fact]
    public void LossyGap_DoesNotStall_ReliableKeepsFlowing()   // §9.1:info を LOSSY に分けないと stall する設計の裏側。LOSSY の欠落は gap 判定しない
    {
        using var p = new FakePeer();
        p.Establish();

        int lossySeen = 0;
        p.DropInitToResp = f =>
        {
            var h = FakePeer.Header(f);
            if (h.Type == FrameType.Data && !h.IsReliable) return Interlocked.Increment(ref lossySeen) % 3 == 1; // 1/3 を落とす
            return false;
        };

        for (int i = 0; i < 60; i++) p.Init.SendLine($"info depth {i} score cp {i}", StreamKind.Lossy);
        p.Init.SendLine("bestmove 7g7f", StreamKind.Reliable);

        // LOSSY の空洞を待たずに bestmove が届くこと(stall しない)
        Assert.True(p.DeliverUntil(() => p.RespGot.Contains("bestmove 7g7f")));
        Assert.False(p.Init.IsClosed || p.Resp.IsClosed);
    }

    [Fact]
    public void InfoFlood_SmallRing_DoesNotOverflow()   // §16-9(crypto core):深い探索の info が ring buffer を枯渇させない(RELIABLE に載せないため)
    {
        using var p = new FakePeer(new ChannelParams
        {
            RingBufferFrames = 16, RingBufferBytes = 4096,           // 意地悪な小リング
            RtoBaseMs = 60, StallRetriggerMs = 120, GapUnrecoverableMs = 80_000,
            PingIdleMs = 3_600_000, AckCoalesceMs = 10, AckPeriodMs = 100,
        });
        p.Establish();

        for (int i = 0; i < 200; i++) p.Init.SendLine($"info depth {i} seldepth {i * 2} score cp {i}", StreamKind.Lossy);   // LOSSY はリング外
        p.Init.SendLine("go btime 3000", StreamKind.Reliable);

        Assert.True(p.DeliverUntil(() => p.RespGot.Contains("go btime 3000")));
        Assert.False(p.Init.IsClosed || p.Resp.IsClosed);            // リング溢れ(RETRY_EXHAUSTED ズレ)が発生していない
    }

    [Fact]
    public void Parking_SuspendsRetryEscalation_AndResumes()   // §9.3/§10:peer 不在は切断理由にしない。復帰後 RTO が再開し、回復不能なら RETRY_EXHAUSTED
    {
        using var p = new FakePeer(new ChannelParams
        {
            RtoBaseMs = 60, RetryMaxAttempts = 2, StallRetriggerMs = 120, GapUnrecoverableMs = 80_000,
            PingIdleMs = 3_600_000, AckCoalesceMs = 10, AckPeriodMs = 150,
        });
        p.Establish();

        p.DropInitToResp = f => FakePeer.IsReliableData(f);   // 下り全滅(=GUI が消えたと仮定)
        // 実運用ではリンク消失を**両側**が把握して停車する(agent は CTL_CH_CLOSED、proxy は transport 切断)。
        // Init だけ停车だと Resp が自分の未 ack ACK を RTO エスカレーションで殺してしまうので両側 parking
        p.Init.SetPeerPresent(false);                          // CTL_CH_CLOSED ヒント相当
        p.Resp.SetPeerPresent(false);
        p.Init.SendLine("go btime 3000", StreamKind.Reliable);

        var until = Environment.TickCount64 + 700;             // エスカレーション停止を確認(退避は最大 ~180ms なので余裕)
        while (Environment.TickCount64 < until) { p.Pump(); Thread.Sleep(20); }
        Assert.False(p.Init.IsClosed);                         // parking 中は殺さない (§10 マトリクス「スリープ→無傷」)
        Assert.Empty(p.InitClosed);

        p.Init.SetPeerPresent(true);                           // CH_OPENED ヒント相当。RTO が再開する
        Assert.True(p.DeliverUntil(() => p.InitClosed.Any(s => s.Contains("RETRY_EXHAUSTED")), 4000),
            "retry escalation did not resume after peer returned");
    }

    [Fact]
    public void Classification_DirectionRules()   // §9.1/§16-8 の分類回帰:stop は RELIABLE(GUI→既定)、未知エンジン出力は LOSSY
    {
        Assert.Equal(StreamKind.Reliable, StreamClassifier.GuiToEngine);   // GUI→エンジンは未知でも RELIABLE 既定

        Assert.Equal(StreamKind.Reliable, StreamClassifier.ClassifyEngineLine("bestmove 7g7f"));
        Assert.Equal(StreamKind.Reliable, StreamClassifier.ClassifyEngineLine("readyok"));
        Assert.Equal(StreamKind.Lossy, StreamClassifier.ClassifyEngineLine("info depth 10 score cp 33 string 角交換"));
        Assert.Equal(StreamKind.Lossy, StreamClassifier.ClassifyEngineLine("bestmova typo-ish"));     // 部分一致させない(先頭トークン完全一致)

        // v4.3.5 §9.1: ハンドシェイク出力は純パススルーで配送保証が必要 → RELIABLE(有界なので ring を圧迫しない)
        Assert.Equal(StreamKind.Reliable, StreamClassifier.ClassifyEngineLine("id name Unknown Engine"));
        Assert.Equal(StreamKind.Reliable, StreamClassifier.ClassifyEngineLine("option name Hash type spin default 64"));
        Assert.Equal(StreamKind.Reliable, StreamClassifier.ClassifyEngineLine("usiok"));
        Assert.Equal(StreamKind.Reliable, StreamClassifier.ClassifyEngineLine("uciok"));   // UCI 移植エンジン救済(v4.3.2)は分類でも対称に

        Assert.True(StreamClassifier.IsEngineHandshakeOutput("id author Somebody"));       // exactly-once フィルタの基準(§14 v4.3.5)
        Assert.True(StreamClassifier.IsEngineHandshakeOutput("usiok"));
        Assert.False(StreamClassifier.IsEngineHandshakeOutput("bestmove 7g7f"));
        Assert.False(StreamClassifier.IsEngineHandshakeOutput("readyok"));                 // readyok は isready の応答。ハンドシェイクブロックではない
        Assert.False(StreamClassifier.IsEngineHandshakeOutput("info string options loaded"));
    }

    [Fact]
    public void HeaderVersionMismatch_ClosesBadFrame()   // §8:ver≠5 → close(1003)
    {
        using var p = new FakePeer();
        var bad = Wire.BuildFrame(Encoding.UTF8.GetBytes(FakePeer.Agent), new byte[Wire.SessionIdBytes], FrameType.Data, StreamKind.Reliable, 1, "x"u8.ToArray());
        bad[0] = 4;   // 古い wire version に化ます
        var v = Assert.Throws<ProtocolViolation>(() => p.Resp.HandleFrameAsync(bad).GetAwaiter().GetResult());
        Assert.Equal(Wire.CloseCode.BadFrame, v.CloseCode);   // 1003
    }

    [Fact]
    public void AgentIdMismatch_ClosesBadFrame()   // §8:agentId はバイト列完全一致。設定ミスは即切断で自己診断
    {
        using var p = new FakePeer();
        var wrong = Wire.BuildFrame(Encoding.UTF8.GetBytes("home-shogi-99"), new byte[Wire.SessionIdBytes], FrameType.Data, StreamKind.Reliable, 1, "x"u8.ToArray());
        var v = Assert.Throws<ProtocolViolation>(() => p.Resp.HandleFrameAsync(wrong).GetAwaiter().GetResult());
        Assert.Equal(Wire.CloseCode.BadFrame, v.CloseCode);   // 1003
    }

    [Fact]
    public void RelayRewrites_HeaderBytes_DetectedAsTamper()   // §16-5:Relay が header を書き換えると検知(AAD バインド)。seq の「後ろへの変更」も AAD 不一致で落ちる
    {
        using var p = new FakePeer();
        p.Establish();

        byte[]? sentSid = null, sentLossy = null;
        p.DropInitToResp = f =>
        {
            var h = FakePeer.Header(f);
            if (h.Type != FrameType.Data) return false;
            if (h.IsReliable && sentSid is null) { sentSid = f; return true; }
            if (!h.IsReliable && sentLossy is null) { sentLossy = f; return true; }
            return false;
        };

        p.Init.SendLine("go btime 3000", StreamKind.Reliable);
        p.Init.SendLine("info depth 5 score cp 12", StreamKind.Lossy);   // LOSSY はジャンプでも復号に進む(§8)ため seq 改変を直接検証できる
        Assert.True(p.DeliverUntil(() => sentSid is not null && sentLossy is not null), "DATA frames never reached transport");

        var sidRewrite = (byte[])sentSid!.Clone();
        sidRewrite[2] ^= 0x80;    // sessionId の先頭ビットを反転 → AAD 不一致
        Assert.Equal(Wire.CloseCode.Tampered,
            Assert.Throws<ProtocolViolation>(() => p.Resp.HandleFrameAsync(sidRewrite).GetAwaiter().GetResult()).CloseCode);

        var seqRewrite = (byte[])sentLossy!.Clone();
        seqRewrite[27] ^= 0x40;   // seq(be64 @20..27)の最下位ビットを反転 → nonce+AAD が同時に化けて復号不能
        Assert.Equal(Wire.CloseCode.Tampered,
            Assert.Throws<ProtocolViolation>(() => p.Resp.HandleFrameAsync(seqRewrite).GetAwaiter().GetResult()).CloseCode);

        // RELIABLE の seq を「後ろへ」書き換えると stall 意味論になる(§8)。改ざん検知は gap エスカレーション側 — ここでは届かないことだけ確認
    }

    [Fact]
    public void PingPong_LivenessAndPeerDead()   // §5.1 v4.3:PING は空 pt、応答は PONG。pongTimeout で PEER_DEAD
    {
        using var p = new FakePeer(new ChannelParams
        {
            RtoBaseMs = 60, StallRetriggerMs = 120, GapUnrecoverableMs = 80_000,
            PingIdleMs = 150, PongTimeoutMs = 350, AckCoalesceMs = 10, AckPeriodMs = 90,
        });
        p.Establish();

        // 上り(Resp→Init)を黙らせると Init が idle PING を打ち、PONG が返って生きていられる
        // → その後 PONG を止めると pongTimeout で PEER_DEAD。ACK が双方向に飛ぶため ping 発火には一方通行が必要
        p.DropRespToInit = _ => true;
        Assert.True(p.DeliverUntil(() => p.InitClosed.Any(s => s.Contains("PEER_DEAD")), 6000),
            "one-way silence did not escalate to PEER_DEAD");
    }

    [Fact]
    public void PingPong_Roundtrip_Active()   // PING→PONG の往復そのもの(双方生存時)
    {
        using var p = new FakePeer(new ChannelParams
        {
            RtoBaseMs = 60, StallRetriggerMs = 120, GapUnrecoverableMs = 80_000,
            PingIdleMs = 150, PongTimeoutMs = 2000, AckCoalesceMs = 10,
            AckPeriodMs = 3_600_000,   // 定期 ACK を止めないと lastRecv が更新され続けて PING が発火しない
        });
        p.Establish();

        // Init が無通信で pingIdle を超えると PING を送る。Resp は即 PONG(+ACK)で応じ、切断に至らない
        // (両方向の ACK で lastRecv が更新されるため ping が遅れることがある → DeliverUntil で待つ)
        Assert.True(p.DeliverUntil(() => p.WireInit.Any(f => FakePeer.Header(f).Type == FrameType.Ping), 4000));
        Assert.True(p.DeliverUntil(() => p.WireResp.Any(f => FakePeer.Header(f).Type == FrameType.Pong), 2000));
        Assert.False(p.Init.IsClosed || p.Resp.IsClosed);   // PONG が間に合えば死なない
    }

    [Fact]
    public void HandshakeTimeout_EstablishmentFails()   // §12:handshakeTimeoutMs。HS_RESP が来なければ落ちる
    {
        using var p = new FakePeer(new ChannelParams { HandshakeTimeoutMs = 300, PingIdleMs = 3_600_000 });

        p.Init.BuildHandshakeStart("gyo");   // 送信だけして応答を待たない
        Assert.True(p.DeliverUntil(() => p.InitClosed.Any(s => s.Contains("handshake timeout")), 3000));
    }
}
