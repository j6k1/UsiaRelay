using System.Text;
using System.Text.Json;

namespace Usia.Shared;

/// <summary>
/// 平文 JSON ボディの生成・解析。§6 の決定性要件により、
/// **生成はキー出現順固定・空白なし**を手組みで行う(T の計算がバイト一致必須)。
/// 解析側は JsonDocument で寛容(順序・未知フィールド許容)だが、T に使う body は必ず受信生バイトを保持する。
/// </summary>
public static class JsonWire
{
    public static string B64(byte[] v) => Convert.ToBase64String(v);

    public static byte[] ParseB64(string s)
    {
        try { return Convert.FromBase64String(s); }
        catch (FormatException e) { throw new ProtocolViolation($"invalid base64: {e.Message}"); }
    }

    private static void W(StringBuilder sb, string key)
    {
        if (sb.Length > 1) sb.Append(',');
        sb.Append('"').Append(key).Append("\":");
    }

    private static void EscapeStringBuilder(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                default:
                    if (c < 0x20 || c == 0x7f) sb.Append($"\\u{(int)c:x4}");
                    else sb.Append(c); // UTF-8 そのまま(日本語エンジン名等を許容)
                    break;
            }
        }
        sb.Append('"');
    }

    private static byte[] ToUtf8(StringBuilder sb) => Encoding.UTF8.GetBytes(sb.ToString());

    // ---- writers (キー順固定) ----

    /// <summary>HS_INIT {ver, sessionId(b64), engine}。order: ver, sessionId, engine。</summary>
    public static byte[] HsInit(int ver, byte[] sessionId, string engine)
    {
        var sb = new StringBuilder("{");
        W(sb, "ver"); sb.Append(ver);
        W(sb, "sessionId"); EscapeStringBuilder(sb, B64(sessionId));
        W(sb, "engine"); EscapeStringBuilder(sb, engine);
        return ToUtf8(sb.Append('}'));
    }

    /// <summary>HS_RESP ok 版 {ver, sessionId, nonceE(b64), ok}。order: ver, sessionId, nonceE, ok。</summary>
    public static byte[] HsRespOk(int ver, byte[] sessionId, byte[] nonceE)
    {
        var sb = new StringBuilder("{");
        W(sb, "ver"); sb.Append(ver);
        W(sb, "sessionId"); EscapeStringBuilder(sb, B64(sessionId));
        W(sb, "nonceE"); EscapeStringBuilder(sb, B64(nonceE));
        W(sb, "ok"); sb.Append("true");
        return ToUtf8(sb.Append('}'));
    }

    /// <summary>HS_RESP 拒否版 {ver, sessionId, ok:false, err}。nonceE は載せない (§6 v4.3: 拒否は平文のまま)。</summary>
    public static byte[] HsRespErr(int ver, byte[] sessionId, string err)
    {
        var sb = new StringBuilder("{");
        W(sb, "ver"); sb.Append(ver);
        W(sb, "sessionId"); EscapeStringBuilder(sb, B64(sessionId));
        W(sb, "ok"); sb.Append("false");
        W(sb, "err"); EscapeStringBuilder(sb, err);
        return ToUtf8(sb.Append('}'));
    }

    /// <summary>ACK {ackR:u64, ackL:u64}(cumulative)。order: ackR, ackL。</summary>
    public static byte[] Ack(ulong ackR, ulong ackL)
    {
        var sb = new StringBuilder("{");
        W(sb, "ackR"); sb.Append(ackR);
        W(sb, "ackL"); sb.Append(ackL);
        return ToUtf8(sb.Append('}'));
    }

    /// <summary>CH_CLOSE {reason}。</summary>
    public static byte[] ChClose(string reason)
    {
        var sb = new StringBuilder("{");
        W(sb, "reason"); EscapeStringBuilder(sb, reason);
        return ToUtf8(sb.Append('}'));
    }

    /// <summary>PING/PONG は空 pt (§5.1 v4.3)。ACK 同梱はしない。</summary>
    public static byte[] EmptyPt() => Array.Empty<byte>();

    /// <summary>CTL_ERR {code, sessionId?, droppedFrom?, droppedTo?}。order: code, sessionId, droppedFrom, droppedTo(null は省略)。</summary>
    public static byte[] CtlErr(string code, byte[]? sessionId = null, ulong? droppedFrom = null, ulong? droppedTo = null)
    {
        var sb = new StringBuilder("{");
        W(sb, "code"); EscapeStringBuilder(sb, code);
        if (sessionId is not null) { W(sb, "sessionId"); EscapeStringBuilder(sb, B64(sessionId)); }
        if (droppedFrom is { } from) { W(sb, "droppedFrom"); sb.Append(from); }
        if (droppedTo is { } to) { W(sb, "droppedTo"); sb.Append(to); }
        return ToUtf8(sb.Append('}'));
    }

    // ---- parsers (寛容) ----

    public sealed record HsInitMsg(int Ver, byte[] SessionId, string Engine);

    public static HsInitMsg? ParseHsInit(ReadOnlySpan<byte> body)
    {
        using var doc = TryDoc(body);
        if (doc is null) return null;
        var r = doc.RootElement;
        if (!r.TryGetProperty("sessionId", out var sid) || !r.TryGetProperty("engine", out var eng)) return null;
        if (sid.ValueKind != JsonValueKind.String || eng.ValueKind != JsonValueKind.String) return null;
        return new HsInitMsg(r.TryGetProperty("ver", out var v) ? v.GetInt32() : 0, ParseB64(sid.GetString()!), eng.GetString() ?? "");
    }

    public sealed record HsRespMsg(int Ver, byte[]? SessionId, byte[]? NonceE, bool Ok, string? Err);

    public static HsRespMsg? ParseHsResp(ReadOnlySpan<byte> body)
    {
        using var doc = TryDoc(body);
        if (doc is null) return null;
        var r = doc.RootElement;
        byte[]? sid = r.TryGetProperty("sessionId", out var s) && s.GetString() is string ss ? ParseB64(ss) : null;
        byte[]? nonce = r.TryGetProperty("nonceE", out var n) && n.GetString() is string ns ? ParseB64(ns) : null;
        bool ok = r.TryGetProperty("ok", out var o) && o.GetBoolean();
        return new HsRespMsg(r.TryGetProperty("ver", out var v) ? v.GetInt32() : 0, sid, nonce, ok,
            r.TryGetProperty("err", out var e) ? e.GetString() : null);
    }

    public sealed record AckMsg(ulong AckR, ulong AckL);

    public static AckMsg? ParseAck(ReadOnlySpan<byte> body)
    {
        using var doc = TryDoc(body);
        if (doc is null) return null;
        var r = doc.RootElement;
        if (!r.TryGetProperty("ackR", out var ar) || !r.TryGetProperty("ackL", out var al)) return null;
        return new AckMsg(ar.GetUInt64(), al.GetUInt64());
    }

    public static string? ParseReason(ReadOnlySpan<byte> body)
    {
        using var doc = TryDoc(body);
        return doc?.RootElement.TryGetProperty("reason", out var r) == true ? r.GetString() : null;
    }

    /// <summary>JSON として不正なら ProtocolViolation(close 1003 に準じる扱い)。</summary>
    private static JsonDocument? TryDoc(ReadOnlySpan<byte> body)
    {
        try
        {
            return JsonDocument.Parse(body.ToArray());
        }
        catch (JsonException)
        {
            throw new ProtocolViolation("malformed JSON body", Wire.CloseCode.BadFrame);
        }
    }
}
