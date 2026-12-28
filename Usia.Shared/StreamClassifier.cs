namespace Usia.Shared;

/// <summary>
/// spec.md v4.3 §9.1 USI 行のストリーム分類。エンドポイントの stdio リーダだけが判定する(VPS は flags を見るだけ)。
/// ・GUI→エンジン: ホワイトリスト/未知を問わず **すべて RELIABLE**(v4.3 の方向別既定。stop 等の致命コマンドを守る)
/// ・エンジン→GUI: bestmove / readyok のみ RELIABLE、info などそれ以外は LOSSY
/// </summary>
public static class StreamClassifier
{
    /// <summary>エンジン側 RELIABLE ホワイトリスト。未知のエンジン出力は LOSSY。
    /// v4.3.5: ハンドシェイク出力(id/option/usiok|uciok)を追加 — 純パススルー(§6)では確立時 flush が無くなり
    /// これらの配送保証が失われるため。行数は有界で起動時にしか現れないので `info` のような ring 圧迫はしない(§9.1)</summary>
    private static readonly HashSet<string> EngineReliable = new(StringComparer.OrdinalIgnoreCase) { "bestmove", "readyok", "id", "option", "usiok", "uciok" };

    /// <summary>
    /// GUI→エンジン方向は常に RELIABLE。定数として公開するが、ホワイトリスト
    /// (position/go/stop/setoption/isready/ucinewgame/quit) は文書上の根拠であり、
    /// 将来 LOSSY に落とすコマンドが増えたときここだけ直す。
    /// </summary>
    public const StreamKind GuiToEngine = StreamKind.Reliable;

    /// <summary>エンジン stdout 行を分類する(改行は既に除去済み想定)。</summary>
    public static StreamKind ClassifyEngineLine(string line)
    {
        var token = FirstToken(line);
        return EngineReliable.Contains(token) ? StreamKind.Reliable : StreamKind.Lossy;
    }

    /// <summary>readyok 判定(GUI の isready への応答)。wdog の解除条件に使う。</summary>
    public static bool IsEngineReadyOk(string line) => FirstToken(line).Equals("readyok", StringComparison.OrdinalIgnoreCase);

    /// <summary>ハンドシェイク出力(`usi` への応答である id/option/usiok|uciok 群)か。
    /// 用途は wdog の解除検出のみ(§14 v4.3.5)。配送自体は純パススルーで内容を変換しない。</summary>
    public static bool IsEngineHandshakeOutput(string line)
    {
        var token = FirstToken(line);
        return token.Equals("id", StringComparison.OrdinalIgnoreCase)
            || token.Equals("option", StringComparison.OrdinalIgnoreCase)
            || token.Equals("usiok", StringComparison.OrdinalIgnoreCase)
            || token.Equals("uciok", StringComparison.OrdinalIgnoreCase);
    }

    private static string FirstToken(string line)
    {
        int i = 0;
        while (i < line.Length && line[i] == ' ') i++;
        int j = i;
        while (j < line.Length && line[j] != ' ' && line[j] != '\t') j++;
        return line[i..j];
    }
}
