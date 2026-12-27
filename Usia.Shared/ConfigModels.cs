using System.Text.Json;

namespace Usia.Shared;

/// <summary>spec.md v4.3 §13 設定ファイル群。読み込み時に検証し、失敗は ConfigException(watchdog が終了コード 2 で止まる根拠)。</summary>
public sealed class RemoteAgentConfig
{
    public required string Endpoint { get; init; }
    public required byte[] AgentIdUtf8 { get; init; }
    public required byte[] Key32 { get; init; }

    public int MaxEngines { get; init; } = 2;
    public int SearchWithoutPeerSec { get; init; } = 600;
    public required IReadOnlyList<EngineEntry> Engines { get; init; }
    public string? DefaultEngine { get; init; }

    public sealed class EngineEntry
    {
        public required string Id { get; init; }
        public required string Path { get; init; }
    }

    private sealed class Dto
    {
        public string? Endpoint { get; set; }
        public string? AgentId { get; set; }
        public string? KeyB64 { get; set; }
        public int MaxEngines { get; set; } = 2;
        public int SearchWithoutPeerSec { get; set; } = 600;
        public List<EngineEntryDto>? Engines { get; set; }
        public string? DefaultEngine { get; set; }

        public sealed class EngineEntryDto
        {
            public string? Id { get; set; }
            public string? Path { get; set; }
        }
    }

    public static RemoteAgentConfig Load(string path)
    {
        var dto = ConfigLoader.Parse<Dto>(path);
        if (!ConfigLoader.EndpointWs(dto.Endpoint)) throw new ConfigException($"{path}: endpoint must be a ws(s):// URL");
        var engines = (dto.Engines ?? []).Select(e =>
        {
            if (string.IsNullOrWhiteSpace(e.Id) || string.IsNullOrWhiteSpace(e.Path))
                throw new ConfigException($"{path}: each engines entry needs id and path");
            return new EngineEntry { Id = e.Id!, Path = e.Path! };
        }).ToList();

        return new RemoteAgentConfig
        {
            Endpoint = dto.Endpoint!,
            AgentIdUtf8 = ConfigLoader.AgentId(dto.AgentId, path),
            Key32 = ConfigLoader.Key(dto.KeyB64, path),
            MaxEngines = dto.MaxEngines,
            SearchWithoutPeerSec = dto.SearchWithoutPeerSec,
            Engines = engines,
            DefaultEngine = dto.DefaultEngine,
        };
    }

    public EngineEntry? FindEngine(string id) => Engines.FirstOrDefault(e => e.Id == id);
}

public sealed class ProxyConfig
{
    public required string Endpoint { get; init; }
    public required byte[] AgentIdUtf8 { get; init; }
    public required byte[] Key32 { get; init; }
    public required string Engine { get; init; }

    private sealed class Dto
    {
        public string? Endpoint { get; set; }
        public string? AgentId { get; set; }
        public string? KeyB64 { get; set; }
        public string? Engine { get; set; }
    }

    public static ProxyConfig Load(string path)
    {
        var dto = ConfigLoader.Parse<Dto>(path);
        if (!ConfigLoader.EndpointWs(dto.Endpoint)) throw new ConfigException($"{path}: endpoint must be a ws(s):// URL");
        if (string.IsNullOrWhiteSpace(dto.Engine)) throw new ConfigException($"{path}: engine is required");

        return new ProxyConfig
        {
            Endpoint = dto.Endpoint!,
            AgentIdUtf8 = ConfigLoader.AgentId(dto.AgentId, path),
            Key32 = ConfigLoader.Key(dto.KeyB64, path),
            Engine = dto.Engine!,
        };
    }
}

public sealed class RelayConfig
{
    public required IReadOnlyList<string> ListenUrls { get; init; }
    /// <summary>§12 maxPendingHandshakes。Relay は AEAD 成否を観測できないため「同時 WS 接続数」上限として強制する。</summary>
    public int MaxPendingHandshakes { get; init; } = 8;
    public int SessionQueueFrames { get; init; } = 64;
    public int SessionQueueBytes { get; init; } = 262_144;
    /// <summary>全セッションキュー合計の上限(§12「全体 8MB」)。</summary>
    public long GlobalQueueBytes { get; init; } = 8L * 1024 * 1024;
    /// <summary>IP あたり接続レート(§12: 10/min)。スキャナ対策で認証の補強ではない。</summary>
    public int IpConnectionsPerMinute { get; init; } = 10;

    private sealed class Dto
    {
        public List<string>? ListenUrls { get; set; }
        public int MaxPendingHandshakes { get; set; } = 8;
        public int SessionQueueFrames { get; set; } = 64;
        public int SessionQueueBytes { get; set; } = 262_144;
    }

    /// <summary>§13 のとおり relay.json は省略可(全部既定値)。</summary>
    public static RelayConfig Load(string? path)
    {
        if (path is null || !File.Exists(path))
            return new RelayConfig { ListenUrls = ["http://0.0.0.0:8710"] };

        var dto = ConfigLoader.Parse<Dto>(path);
        var urls = dto.ListenUrls is { Count: > 0 } ls ? ls : ["http://0.0.0.0:8710"];
        return new RelayConfig
        {
            ListenUrls = urls,
            MaxPendingHandshakes = dto.MaxPendingHandshakes,
            SessionQueueFrames = dto.SessionQueueFrames,
            SessionQueueBytes = dto.SessionQueueBytes,
        };
    }
}

internal static class ConfigLoader
{
    private static readonly JsonSerializerOptions Opts = new() { PropertyNameCaseInsensitive = true, AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip };

    public static T Parse<T>(string path) where T : class, new()
    {
        string json;
        try { json = File.ReadAllText(path); }
        catch (IOException e) { throw new ConfigException($"cannot read config '{path}': {e.Message}"); }
        return JsonSerializer.Deserialize<T>(json, Opts) ?? throw new ConfigException($"{path}: empty or invalid JSON");
    }

    public static bool EndpointWs(string? endpoint) =>
        endpoint is not null && (endpoint.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) ||
                                 endpoint.StartsWith("wss://", StringComparison.OrdinalIgnoreCase));

    /// <summary>agentId を UTF-8 1..128B として検証 (§4/§5/§13)。</summary>
    public static byte[] AgentId(string? agentId, string path)
    {
        if (string.IsNullOrEmpty(agentId)) throw new ConfigException($"{path}: agentId is required");
        try { return Wire.EncodeAgentId(agentId); }
        catch (ConfigException e) { throw new ConfigException($"{path}: {e.Message}"); }
    }

    /// <summary>keyB64 を 32 バイトとして検証 (§4)。Relay は鍵を持たないためここでは呼ばれない。</summary>
    public static byte[] Key(string? keyB64, string path)
    {
        if (string.IsNullOrWhiteSpace(keyB64)) throw new ConfigException($"{path}: keyB64 is required");
        byte[] key;
        try { key = Convert.FromBase64String(keyB64); }
        catch (FormatException) { throw new ConfigException($"{path}: keyB64 is not valid base64"); }
        if (key.Length != Aead.KeyBytes) throw new ConfigException($"{path}: keyB64 must decode to {Aead.KeyBytes} bytes, was {key.Length}");
        return key;
    }
}
