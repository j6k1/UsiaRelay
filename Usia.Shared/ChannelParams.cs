namespace Usia.Shared;

/// <summary>spec.md v4.3 §12 パラメータ。既定値をそのまま使う。</summary>
public sealed class ChannelParams
{
    public int MaxEngines { get; init; } = 2;
    public int SearchWithoutPeerSec { get; init; } = 600;

    /// <summary>RELIABLE のみ。LOSSY は ring buffer に載せない。</summary>
    public int RingBufferFrames { get; init; } = 512;
    public long RingBufferBytes { get; init; } = 8L * 1024 * 1024;

    /// <summary>再送: 指数バックオフ rtoBaseMs×2^attempt、上限 8s。</summary>
    public int RtoBaseMs { get; init; } = 1500;
    public const int RtoCapMs = 8000;
    public int RetryMaxAttempts { get; init; } = 6;

    /// <summary>RELIABLE 空洞の促進(既定 2×rto)と最終エスカレーション。</summary>
    public int StallRetriggerMs { get; init; } = 3000; // = 2 × rtoBaseMs
    public int GapUnrecoverableMs { get; init; } = 8000;

    /// <summary>アプリ層死活監視。</summary>
    public int PingIdleMs { get; init; } = 20_000;
    public int PongTimeoutMs { get; init; } = 10_000;

    /// <summary>HS_INIT→AUTH。エンジン起動〜isready を含むため v4.3 で 5s→15s。</summary>
    public int HandshakeTimeoutMs { get; init; } = 15_000;

    // ---- ACK / flush の実装細部(仕様側の「最低 RTT に 1 回」を満たす周期)----

    /// <summary>ACK をマージして送る最大間隔。</summary>
    public int AckCoalesceMs { get; init; } = 250;
    /// <summary>無通信でも 1 秒に 1 回は ACK を送り、再接続後のデッドロックを防ぐ(§9.2)。</summary>
    public int AckPeriodMs { get; init; } = 1000;

    public int BackoffMs(int attempt) => Math.Min(RtoCapMs, RtoBaseMs * (1 << Math.Min(attempt, 4)));

    /// <summary>§13 の設定値から §12 パラメータを組み立てる(残りは既定値)。</summary>
    public static ChannelParams FromConfig(RemoteAgentConfig cfg) => new()
    {
        MaxEngines = cfg.MaxEngines,
        SearchWithoutPeerSec = cfg.SearchWithoutPeerSec,
    };
}
