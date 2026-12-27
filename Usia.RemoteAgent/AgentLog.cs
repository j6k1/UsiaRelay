using System.Text;

namespace Usia.RemoteAgent;

/// <summary>
/// stderr への単一行ログ(watchdog バッチが stdout ごと agent.log に束ねる前提 §10)。
/// サード製ロガーを入れずに足音だけ小さく。平文・鍵の中身は絶対に載せない(§11 の原則は自宅側でも同じ)。
/// </summary>
public sealed class AgentLog(string tag)
{
    /// <summary>BOM なし UTF-8。子プロセス stdio とコンソールで共用する(§14)。</summary>
    public static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly object _lock = new();

    public void Info(string msg) => Write("info ", msg);
    public void Warn(string msg) => Write("warn ", msg);
    public void Err(string msg) => Write("error", msg);

    private void Write(string level, string msg)
    {
        lock (_lock)
        {
            try { Console.Error.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [{tag}] {msg}"); }
            catch (IOException) { /* ログのために落とさない */ }
        }
    }
}
