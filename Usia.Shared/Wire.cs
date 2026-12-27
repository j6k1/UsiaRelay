using System.Buffers.Binary;
using System.Text;

namespace Usia.Shared;

/// <summary>spec.md v4.3 §5 ワイヤフォーマットの共通定義。</summary>
public static class Wire
{
    public const byte Version = 5;

    /// <summary>ヘッダは固定部 28B + idLen。総長は可変。</summary>
    public const int FixedHeaderLength = 28;

    public const int MaxAgentIdBytes = 128;
    public const int SessionIdBytes = 16;

    /// <summary>AES-GCM タグ長 (§7)。body は [ciphertext][tag]。</summary>
    public const int TagBytes = 16;

    /// <summary>§12 maxFrameBytes: WS メッセージ 1 通(header 込み)の既定上限。超過は close(1009)。</summary>
    public const int MaxFrameBytes = 65536;

    /// <summary>WebSocket close code(spec が意味を規定。RFC の定石とは対応が異なる点に注意)。</summary>
    public static class CloseCode
    {
        public const ushort Normal = 1000;
        public const ushort Tampered = 1002;        // AEAD タグ検証失敗 (§7)、RELIABLE 空洞の最終切断
        public const ushort BadFrame = 1003;        // ver / agentId 不一致、不正ヘッダ (§5/§8)
        public const ushort PolicyViolation = 1008; // ハンドシェイク手順違反・AUTH 失敗・重複 HS (§6/§8)
        public const ushort TooBig = 1009;          // maxFrameBytes 超過 (§12)
    }

    /// <summary>フレームを header+body に分割して返す。不正なら false(呼び出し側は close 1003)。</summary>
    public static bool TrySplit(byte[] frame, out FrameHeader? header, out byte[] body)
    {
        header = null;
        body = Array.Empty<byte>();

        if (frame.Length < FixedHeaderLength + 1) return false;
        int idLen = frame[1];
        if (idLen < 1 || idLen > MaxAgentIdBytes) return false;
        int total = FixedHeaderLength + idLen;
        if (frame.Length < total) return false;

        var headerBytes = new byte[total];
        Array.Copy(frame, 0, headerBytes, 0, total);

        var sessionId = new byte[SessionIdBytes];
        Array.Copy(frame, 2, sessionId, 0, SessionIdBytes);

        var agentId = new byte[idLen];
        Array.Copy(frame, FixedHeaderLength, agentId, 0, idLen); // ヘッダ末尾の可変長 agentId を保持

        var h = new FrameHeader(headerBytes, sessionId, (FrameType)frame[18], frame[19], BinaryPrimitives.ReadUInt64BigEndian(frame.AsSpan(20, 8)), agentId);
        if (!Enum.IsDefined(h.Type)) return false;

        header = h;
        int bodyLen = frame.Length - total;
        if (bodyLen > 0)
        {
            body = new byte[bodyLen];
            Array.Copy(frame, total, body, 0, bodyLen);
        }
        return true;
    }

    /// <summary>ヘッダ + body から送信フレームを組み立てる。返り値をそのまま WS に送る。</summary>
    public static byte[] BuildFrame(byte[] agentIdUtf8, byte[] sessionId, FrameType type, StreamKind stream, ulong seq, byte[]? body)
    {
        if (agentIdUtf8.Length is < 1 or > MaxAgentIdBytes) throw new ArgumentException("agentId must be 1..128 UTF-8 bytes", nameof(agentIdUtf8));
        if (sessionId.Length != SessionIdBytes) throw new ArgumentException("sessionId must be 16 bytes", nameof(sessionId));

        int idLen = agentIdUtf8.Length;
        var frame = new byte[FixedHeaderLength + idLen + (body?.Length ?? 0)];
        frame[0] = Version;
        frame[1] = (byte)idLen;
        sessionId.AsSpan().CopyTo(frame.AsSpan(2, SessionIdBytes));
        frame[18] = (byte)type;
        frame[19] = (byte)stream; // bit0: 0=RELIABLE / 1=LOSSY
        BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(20, 8), seq);
        agentIdUtf8.CopyTo(frame.AsSpan(FixedHeaderLength));
        if (body is not null) body.CopyTo(frame.AsSpan(FixedHeaderLength + idLen));
        return frame;
    }

    /// <summary>UTF-8 文字列を詰めた agentId バイト列を妥当性チェック付きで得る (§4/§13)。</summary>
    public static byte[] EncodeAgentId(string agentId)
    {
        var bytes = Encoding.UTF8.GetBytes(agentId);
        if (bytes.Length is < 1 or > MaxAgentIdBytes)
            throw new ConfigException($"agentId must be 1..{MaxAgentIdBytes} UTF-8 bytes, was {bytes.Length}: \"{agentId}\"");
        return bytes;
    }

    public static string AgentIdToString(byte[] agentIdUtf8) => Encoding.UTF8.GetString(agentIdUtf8);
}

public enum FrameType : byte
{
    HsInit = 0x01,
    HsResp = 0x02,
    Auth = 0x03,
    Data = 0x04,
    Ack = 0x05,
    ChClose = 0x06,
    Ping = 0x07,
    Pong = 0x08,
    CtlEngineId = 0x10,
    CtlChOpened = 0x11,
    CtlChClosed = 0x12,
    CtlErr = 0x13,
}

public enum StreamKind : byte
{
    /// <summary>flags bit0 = 0。ring buffer + ACK + 再送の対象。</summary>
    Reliable = 0,
    /// <summary>flags bit0 = 1。破棄可(info 等)。</summary>
    Lossy = 1,
}

/// <summary>受信ヘッダ。RawBytes は受信バイト列そのもので、AAD にそのまま使う(再構築しない)。</summary>
public sealed class FrameHeader
{
    public FrameHeader(byte[] rawBytes, byte[] sessionId, FrameType type, byte flags, ulong seq, byte[] agentId)
    {
        RawBytes = rawBytes;
        SessionId = sessionId;
        Type = type;
        Flags = flags;
        Seq = seq;
        AgentId = agentId;
    }

    public byte Version => RawBytes[0];
    /// <summary>AAD に使う正確なヘッダバイト列(固定 28B + idLen)。</summary>
    public byte[] RawBytes { get; }
    public byte[] SessionId { get; }
    public FrameType Type { get; }
    public byte Flags { get; }
    public ulong Seq { get; }
    public byte[] AgentId { get; }

    public bool IsReliable => (Flags & 1) == 0;
    public StreamKind Stream => IsReliable ? StreamKind.Reliable : StreamKind.Lossy;
    public int StreamTag => Flags & 1; // §7 nonce[0]
}

/// <summary>プロトコル違反。close code を伴って伝播する。</summary>
public sealed class ProtocolViolation(string message, ushort closeCode = Wire.CloseCode.PolicyViolation) : Exception(message)
{
    public ushort CloseCode { get; } = closeCode;
}

/// <summary>設定エラー(watchdog バッチが終了コード 2 で停止するための区別用)。</summary>
public sealed class ConfigException(string message) : Exception(message);
