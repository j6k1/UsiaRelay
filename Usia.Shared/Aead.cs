using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Usia.Shared;

/// <summary>
/// spec.md v4.3 §4 鍵導出・§6 トランスクリプトハッシュ T・§7 AEAD。
/// セッション鍵は共有鍵 K から HKDF-SHA512 で導出し、K をそのまま AES-GCM に使わない。
/// ノンスは nonce[0] = streamTag(flags & 1) —— ストリーム間の同一 seq 衝突防止 (v4.3)。
/// </summary>
public static class Aead
{
    public const int KeyBytes = 32;

    // v4.3: wire ver=5 に対して info 文字列は対で更新する (§4)。
    private static readonly byte[] InfoInit = "USIAgent/5 init->resp"u8.ToArray();
    private static readonly byte[] InfoResp = "USIAgent/5 resp->init"u8.ToArray();

    /// <summary>salt = sessionId || nonceE から kInit(Proxy→Agent)/kResp(Agent→Proxy) を導出。</summary>
    public static (byte[] KInit, byte[] KResp) DeriveKeys(byte[] sharedK, byte[] sessionId, byte[] nonceE)
    {
        if (sharedK.Length != KeyBytes) throw new ConfigException($"keyB64 must decode to {KeyBytes} bytes");
        var salt = new byte[sessionId.Length + nonceE.Length];
        sessionId.CopyTo(salt, 0);
        nonceE.CopyTo(salt, sessionId.Length);

        var kInit = HKDF.DeriveKey(HashAlgorithmName.SHA512, sharedK, KeyBytes, salt, InfoInit);
        var kResp = HKDF.DeriveKey(HashAlgorithmName.SHA512, sharedK, KeyBytes, salt, InfoResp);
        return (kInit, kResp);
    }

    /// <summary>T = SHA256(be32(len(HS_INIT.body)) || HS_INIT.body || be32(len(HS_RESP.body)) || HS_RESP.body)。body は生バイト (§6)。</summary>
    public static byte[] TranscriptHash(ReadOnlySpan<byte> hsInitBody, ReadOnlySpan<byte> hsRespBody)
    {
        var buf = new byte[4 + hsInitBody.Length + 4 + hsRespBody.Length];
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(0, 4), hsInitBody.Length);
        hsInitBody.CopyTo(buf.AsSpan(4));
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(4 + hsInitBody.Length, 4), hsRespBody.Length);
        hsRespBody.CopyTo(buf.AsSpan(8 + hsInitBody.Length));
        return SHA256.HashData(buf);
    }

    /// <summary>§7 nonce = streamTag(1B) || be24(0)(3B) || be64(seq)。AUTH は seq=0 のため全ゼロ。</summary>
    public static byte[] BuildNonce(int streamTag, ulong seq)
    {
        var nonce = new byte[12];
        nonce[0] = (byte)streamTag; // [1..3] はゼロのまま
        BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4, 8), seq);
        return nonce;
    }

    /// <summary>ラベル (§7): HS/DT/AK/CL/PP。</summary>
    private static ReadOnlySpan<byte> Label(FrameType type) => type switch
    {
        FrameType.Auth => "HS"u8,
        FrameType.Data => "DT"u8,
        FrameType.Ack => "AK"u8,
        FrameType.ChClose => "CL"u8,
        FrameType.Ping or FrameType.Pong => "PP"u8,
        _ => throw new ArgumentException($"no AEAD label for {type}"),
    };

    /// <summary>AAD = label(2B) || header。AUTH のみ +T を追加。</summary>
    public static byte[] BuildAad(FrameType type, ReadOnlySpan<byte> headerBytes, ReadOnlySpan<byte> transcript = default)
    {
        var label = Label(type);
        int extra = type == FrameType.Auth ? transcript.Length : 0;
        var aad = new byte[label.Length + headerBytes.Length + extra];
        label.CopyTo(aad.AsSpan());
        headerBytes.CopyTo(aad.AsSpan(label.Length));
        if (extra > 0) transcript.CopyTo(aad.AsSpan(label.Length + headerBytes.Length));
        return aad;
    }

    /// <summary>AEAD 封緘。返り値は [ciphertext][tag 16B]。</summary>
    public static byte[] Seal(byte[] key, FrameType type, int streamTag, ulong seq,
        ReadOnlySpan<byte> headerBytes, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> transcript = default)
    {
        var nonce = BuildNonce(streamTag, seq);
        var aad = BuildAad(type, headerBytes, transcript);
        var ct = new byte[plaintext.Length];
        var tag = new byte[Wire.TagBytes];
        using var aes = new AesGcm(key, Wire.TagBytes);
        aes.Encrypt(nonce, plaintext, ct, tag, aad);

        var body = new byte[ct.Length + Wire.TagBytes];
        ct.CopyTo(body, 0);
        tag.CopyTo(body, ct.Length);
        return body;
    }

    /// <summary>AEAD 開封。平文を返す。タグ不一致は CryptographicException(呼び出し側は即 close(1002)、平文ログなし)。</summary>
    public static byte[] Open(byte[] key, FrameType type, int streamTag, ulong seq,
        ReadOnlySpan<byte> headerBytes, ReadOnlySpan<byte> ctTag, ReadOnlySpan<byte> transcript = default)
    {
        if (ctTag.Length < Wire.TagBytes) throw new CryptographicException("frame shorter than tag");
        var nonce = BuildNonce(streamTag, seq);
        var aad = BuildAad(type, headerBytes, transcript);

        int ctLen = ctTag.Length - Wire.TagBytes;
        var pt = new byte[ctLen];
        using var aes = new AesGcm(key, Wire.TagBytes);
        aes.Decrypt(nonce, ctTag.Slice(0, ctLen), ctTag.Slice(ctLen, Wire.TagBytes), pt, aad);
        return pt;
    }
}
