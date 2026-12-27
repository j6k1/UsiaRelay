using System.Text;
using System.Text.Json;
using Usia.Shared;
using Xunit;

namespace Usia.Tests;

/// <summary>
/// spec.md §16-1 固定テストベクトル(入力 → 期待暗号文)。Windows と Ubuntu で同一結果を確認するため、
/// ハードコードではなく「決定的な生成手順 + 確定ファイル(vectors.json)との一致」で持つ。
///
///   再生成:  $env:USIA_GEN_VECTORS='1' の状態で Vectors_Regenerate を実行
///
/// 鍵・nonce は base64 リテラルを手書きしない(長さミスの温床)。C# の決定的式から作り、
/// vectors.json に載せる base64 は生成時に Convert.ToBase64String で導出する。
///
/// 必ず含める(§16-1): ・ストリームを跨いだ同一 seq のペア(§7 streamTag ノンス分離)
///                   ・長め agentId(40B)の AAD バインド一致
/// </summary>
public static class Vectors
{
    // ---- 固定入力(絶対に触らない:変えたら vectors.json を再生成してコミットする)----
    /// <summary>共有鍵 K(32B)。i*7+1 mod 256 の決定的列。</summary>
    public static readonly byte[] Key32 = Enumerable.Range(0, 32).Select(i => (byte)(i * 7 + 1)).ToArray();

    /// <summary>sessionId(16B)。**nonceE から導出しない**方針(§4)。0x00..0x0f。</summary>
    public static readonly byte[] SessionId = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();

    /// <summary>nonceE(16B、Initiator 生成の乱数の代替)。0xa5^i の決定的列。</summary>
    public static readonly byte[] NonceE = Enumerable.Range(0, 16).Select(i => (byte)(0xa5 ^ i)).ToArray();

    public const string AgentShort = "home-shogi-01";
    public const string AgentLong40 = "AAAAAAAAAABBBBBBBBBBCCCCCCCCCCDDDDDDDDDD";             // ちょうど 40B (§16-1)

    /// <summary>全ケースの定義。生成と検証で同じ関数を使う(手順自体が仕様デモになるように書く)。</summary>
    public record Case(string Name, string KeyRole, string AgentKind, FrameType Type, StreamKind Stream, ulong Seq, string PlainUtf8);

    public static readonly Case[] Cases =
    [
        new("auth_init_seq0", "init", "short", FrameType.Auth, StreamKind.Reliable, 0, ""),
        new("data_rel_s1_go_jp", "init", "short", FrameType.Data, StreamKind.Reliable, 1, "go btime 3000 byoyomi 30+6"),
        // ↓ §7 の回帰テスト本体:同一鍵・同一 seq でも streamTag が違うので暗号文は別物でなければならない
        new("data_lossy_s1_info_jp", "resp", "short", FrameType.Data, StreamKind.Lossy, 1, "info depth 24 seldepth 31 score cp 46 string 先手 豊神"),
        new("ack_rel_s2", "resp", "short", FrameType.Ack, StreamKind.Reliable, 2, "{\"ackR\":1,\"ackL\":0}"),
        new("chclose_rel_s3", "init", "long40", FrameType.ChClose, StreamKind.Reliable, 3, "{\"reason\":\"RETRY_EXHAUSTED\"}"),
        // ↓ 長め agentId(40B)の AAD バインド(header = 28B + idLen=40)
        new("data_longagent_s1", "resp", "long40", FrameType.Data, StreamKind.Reliable, 1, "bestmove 7g7f"),
        new("ping_lossy_s9", "init", "long40", FrameType.Ping, StreamKind.Lossy, 9, ""),
    ];

    public static byte[] AgentBytes(string kind) => kind switch
    {
        "short" => Encoding.UTF8.GetBytes(AgentShort),
        "long40" => Encoding.UTF8.GetBytes(AgentLong40),
        _ => throw new ArgumentException(kind),
    };

    /// <summary>ケースを実際に暗号化して (headerHex, ctTagB64) を返す。生成/検証共用。</summary>
    public static (string HeaderHex, string CtTagB64) Compute(Case c)
    {
        var (kInit, kResp) = Aead.DeriveKeys(Key32, SessionId, NonceE);
        var key = c.KeyRole == "init" ? kInit : kResp;

        // AUTH の T はハンドシェイク body から (§6 step4)。body は JsonWire の決定 writer 出力そのもの
        byte[] hsInitBody = JsonWire.HsInit(Wire.Version, SessionId, "gyo");
        byte[] hsRespBody = JsonWire.HsRespOk(Wire.Version, SessionId, NonceE);
        var t = Aead.TranscriptHash(hsInitBody, hsRespBody);

        var header = Wire.BuildFrame(AgentBytes(c.AgentKind), SessionId, c.Type, c.Stream, c.Seq, null);
        var body = Aead.Seal(key, c.Type, (int)c.Stream & 1, c.Seq, header, Encoding.UTF8.GetBytes(c.PlainUtf8), t);
        return (Convert.ToHexString(header), Convert.ToBase64String(body));
    }

    /// <summary>vectors.json(プロジェクト直下・ビルド出力にコピーされる)の探索。</summary>
    public static string VectorsPath()
    {
        var inOut = Path.Combine(AppContext.BaseDirectory, "vectors.json");
        if (File.Exists(inOut)) return inOut;

        // 生成モード用:プロジェクトディレクトリを辿る(bin/Debug/net10.0 → Usia.Tests)
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent!)
            foreach (var f in Directory.EnumerateFiles(dir.FullName, "vectors.json", SearchOption.TopDirectoryOnly))
                return f;

        throw new FileNotFoundException("vectors.json not found");
    }

    /// <summary>プロジェクトディレクトリを辿る(bin/Debug/net10.0 → Usia.Tests)。生成モード専用。</summary>
    public static string? FindProjectRootForGeneration()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent!)
            if (File.Exists(Path.Combine(dir.FullName, "Usia.Tests.csproj"))) return dir.FullName;
        return null;
    }

    /// <summary>vectors.json の本文。生成/検証で同一関数(キー順固定)。</summary>
    public static string BuildDocument()
    {
        var sb = new StringBuilder();
        sb.Append("{\n  \"note\": \"spec.md v4.3 §16-1 test vectors. regenerate: USIA_GEN_VECTORS=1 then run Vectors_Regenerate\",\n");
        sb.Append($"  \"wireVersion\": {Wire.Version},\n");
        sb.Append($"  \"keyB64\": \"{Convert.ToBase64String(Key32)}\",\n");
        sb.Append($"  \"sessionIdB64\": \"{Convert.ToBase64String(SessionId)}\",\n");
        sb.Append($"  \"nonceEB64\": \"{Convert.ToBase64String(NonceE)}\",\n");
        sb.Append("  \"cases\": [\n");
        for (int i = 0; i < Cases.Length; i++)
        {
            var c = Cases[i];
            var (hdr, ct) = Compute(c);
            sb.Append($"    {{\"name\":\"{c.Name}\",\"keyRole\":\"{c.KeyRole}\",\"agent\":\"{c.AgentKind}\",\"type\":\"{c.Type}\",\"stream\":\"{(c.Stream == StreamKind.Reliable ? "RELIABLE" : "LOSSY")}\",\"seq\":{c.Seq},\"ptUtf8\":\"{JsonEncodedText.Encode(c.PlainUtf8)}\",\"headerHex\":\"{hdr}\",\"ctTagB64\":\"{ct}\"}}");
            sb.Append(i < Cases.Length - 1 ? ",\n" : "\n");
        }
        sb.Append("  ]\n}\n");
        return sb.ToString();
    }
}

public class VectorTests
{
    [Fact]
    public void Vectors_Regenerate()   // USIA_GEN_VECTORS=1 のときだけ実害がある
    {
        if (Environment.GetEnvironmentVariable("USIA_GEN_VECTORS") != "1") return;

        var root = Vectors.FindProjectRootForGeneration() ?? throw new InvalidOperationException("project root not found");
        File.WriteAllText(Path.Combine(root, "vectors.json"), Vectors.BuildDocument());
        Assert.True(File.Exists(Path.Combine(root, "vectors.json")));
    }

    [Fact]
    public void Vectors_MatchCommittedFile()
    {
        if (Environment.GetEnvironmentVariable("USIA_GEN_VECTORS") == "1") return; // 生成実行中はスキップ

        var expected = JsonDocument.Parse(File.ReadAllText(Vectors.VectorsPath()));
        var actual = JsonDocument.Parse(Vectors.BuildDocument());
        Assert.Equal(expected.RootElement.GetRawText(), actual.RootElement.GetRawText()); // key 順まで固定された生成なので素朴に比較できる
    }

    [Fact]
    public void FixedInputs_HaveExactLengths()   // §13: keyB64=32B / sessionId=16B / nonceE=16B。長さミスの即検出
    {
        Assert.Equal(32, Vectors.Key32.Length);
        Assert.Equal(Wire.SessionIdBytes, Vectors.SessionId.Length);
        Assert.Equal(16, Vectors.NonceE.Length);
        Assert.Equal(40, Encoding.UTF8.GetByteCount(Vectors.AgentLong40));   // §16-1 の長め agentId
    }

    [Fact]
    public void CrossStream_SameSeq_DifferentCiphertext_AndNoCrossOpen()
    {
        // §7 v4.3 の致命バグ回帰:同一鍵・同一 seq でも streamTag が違うので完全に独立
        var kResp = Aead.DeriveKeys(Vectors.Key32, Vectors.SessionId, Vectors.NonceE).KResp;
        var lossyHdr = Wire.BuildFrame(Encoding.UTF8.GetBytes(Vectors.AgentShort), Vectors.SessionId, FrameType.Data, StreamKind.Lossy, 1, null);
        var relHdr = Wire.BuildFrame(Encoding.UTF8.GetBytes(Vectors.AgentShort), Vectors.SessionId, FrameType.Data, StreamKind.Reliable, 1, null);

        // 同じ鍵(resp)・同じ seq=1 でも flags の streamTag が違う → ノンスが分離され暗号文は別物
        var lossy = Aead.Seal(kResp, FrameType.Data, 1, 1, lossyHdr, "x"u8);
        var reliable = Aead.Seal(kResp, FrameType.Data, 0, 1, relHdr, "x"u8);
        Assert.NotEqual(Convert.ToHexString(lossy), Convert.ToHexString(reliable));

        // LOSSY の暗号文を RELIABLE(streamTag=0)で開こうとすると落ちる(AAD+ノンス両方で束縛)。
        // ヘッダごと入れ替えても AAD 不一致で同じく失敗する——どちらの経路でも交差開封は不可能
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() =>
            Aead.Open(kResp, FrameType.Data, 0, 1, lossyHdr, lossy));      // streamTag だけ不一致
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() =>
            Aead.Open(kResp, FrameType.Data, 0, 1, relHdr, lossy));         // ヘッダの flags も不一致
    }

    [Fact]
    public void AgentId_IsBoundInAad()
    {
        // agentId を 1 バイト変えただけで開けなくなる(header → AAD バインド。§8 の完全一致と二重の防御)
        var kInit = Aead.DeriveKeys(Vectors.Key32, Vectors.SessionId, Vectors.NonceE).KInit;

        var header = Wire.BuildFrame(Encoding.UTF8.GetBytes(Vectors.AgentShort), Vectors.SessionId, FrameType.Data, StreamKind.Reliable, 1, null);
        var body = Aead.Seal(kInit, FrameType.Data, 0, 1, header, "go"u8);

        var tamperedId = Encoding.UTF8.GetBytes("home-shogi-02"); // 1 バイト違い
        var otherHeader = Wire.BuildFrame(tamperedId, Vectors.SessionId, FrameType.Data, StreamKind.Reliable, 1, null);
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() =>
            Aead.Open(kInit, FrameType.Data, 0, 1, otherHeader, body));

        // 40B agentId でも同じ束縛が効く(可変長 header を AAD に全部含める §7)。長さ違いはヘッダ長から割れる
        var longHdr = Wire.BuildFrame(Encoding.UTF8.GetBytes(Vectors.AgentLong40), Vectors.SessionId, FrameType.Data, StreamKind.Reliable, 1, null);
        var longBody = Aead.Seal(kInit, FrameType.Data, 0, 1, longHdr, "bestmove 7g7f"u8);
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() =>
            Aead.Open(kInit, FrameType.Data, 0, 1, header, longBody));      // 40B の暗号文を 13B ヘッダでは開けない
    }

    [Fact]
    public void Label_IsBoundInAad_AuthVsData()
    {
        // §16-4:AUTH の暗号文を DATA として流用できない(label が AAD に束縛)
        var (authHdrHex, authBody) = Vectors.Compute(Vectors.Cases.First(c => c.Name == "auth_init_seq0"));
        var kInit = Aead.DeriveKeys(Vectors.Key32, Vectors.SessionId, Vectors.NonceE).KInit;

        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() =>
            Aead.Open(kInit, FrameType.Data, 0, 1, Convert.FromHexString(authHdrHex), Convert.FromBase64String(authBody)));
    }
}
