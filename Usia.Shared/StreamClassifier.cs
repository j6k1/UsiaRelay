namespace Usia.Shared;

/// <summary>
/// spec.md v4.3 §9.1 USI 行のストリーム分類。エンドポイントの stdio リーダだけが判定する(VPS は flags を見るだけ)。
/// ・GUI→エンジン: ホワイトリスト/未知を問わず **すべて RELIABLE**(v4.3 の方向別既定。stop 等の致命コマンドを守る)
/// ・エンジン→GUI: bestmove / readyok のみ RELIABLE、info などそれ以外は LOSSY
/// </summary>
public static class StreamClassifier
{
    /// <summary>エンジン側 RELIABLE ホワイトリスト(固定)。未知のエンジン出力は LOSSY。</summary>
    private static readonly HashSet<string> EngineReliable = new(StringComparer.OrdinalIgnoreCase) { "bestmove", "readyok" };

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

    /// <summary>起動シーケンス(usi 応答の id/option/usook、定数評価中の出力など)の取り出し用。ブート捕捉分は RELIABLE で送る。</summary>
    public static bool IsEngineReadyOk(string line) => FirstToken(line).Equals("readyok", StringComparison.OrdinalIgnoreCase);

    private static string FirstToken(string line)
    {
        int i = 0;
        while (i < line.Length && line[i] == ' ') i++;
        int j = i;
        while (j < line.Length && line[j] != ' ' && line[j] != '\t') j++;
        return line[i..j];
    }
}
