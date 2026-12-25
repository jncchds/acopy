using System.Buffers.Binary;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace ACopy.Api.Docker;

public record ContainerSummary(
    string Id, string Name, string Image, string State, string Status, IReadOnlyDictionary<string, string> Labels);

public record ContainerDetails(
    string Id, string Name, string Image, bool Running,
    IReadOnlyDictionary<string, string> Env, IReadOnlyDictionary<string, string> Labels)
{
    /// <summary>HostConfig.NetworkMode: "bridge", "host", "container:…", "none" or a network name.</summary>
    public string NetworkMode { get; init; } = "";
    public IReadOnlyList<ContainerNetwork> Networks { get; init; } = [];
    /// <summary>TCP ports the image declares (EXPOSE), e.g. 5432.</summary>
    public IReadOnlyList<int> ExposedPorts { get; init; } = [];
    /// <summary>TCP ports published on the host.</summary>
    public IReadOnlyList<PublishedPort> PublishedPorts { get; init; } = [];
    /// <summary>HostConfig.Memory in bytes; 0 = no limit.</summary>
    public long MemoryLimit { get; init; }
    /// <summary>The exact image the container was created from (sha256:…), even if its tag has moved since.</summary>
    public string ImageId { get; init; } = "";
}

public record ContainerNetwork(string Name, string? IpAddress, string? Gateway, IReadOnlyList<string> Aliases);

public record PublishedPort(int ContainerPort, string? HostIp, int HostPort);

/// <summary>
/// Minimal Docker Engine API client over the unix socket — just what ACopy needs
/// (list, inspect, exec with demultiplexed stdout/stderr). Unversioned paths, so it
/// talks to whatever API version the daemon speaks.
/// </summary>
public class DockerClient
{
    private readonly HttpClient _http;
    private readonly DockerOptions _opt;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Human-readable endpoint, for the UI.</summary>
    public string Endpoint { get; }
    private readonly string? _unixPath;

    public DockerClient(IOptions<DockerOptions> opt)
    {
        _opt = opt.Value;
        var host = !string.IsNullOrWhiteSpace(_opt.Host) ? _opt.Host.Trim()
            : Environment.GetEnvironmentVariable("DOCKER_HOST") is { Length: > 0 } envHost ? envHost
            : "unix://" + _opt.Socket;
        Endpoint = host;

        if (host.StartsWith("unix://", StringComparison.OrdinalIgnoreCase))
        {
            _unixPath = host["unix://".Length..];
            var handler = new SocketsHttpHandler
            {
                ConnectCallback = async (_, ct) =>
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try
                    {
                        await socket.ConnectAsync(new UnixDomainSocketEndPoint(_unixPath), ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                },
            };
            _http = new HttpClient(handler) { BaseAddress = new Uri("http://docker/"), Timeout = Timeout.InfiniteTimeSpan };
        }
        else if (host.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase) || host.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            var tls = _opt.Tls || Environment.GetEnvironmentVariable("DOCKER_TLS_VERIFY") == "1" || host.StartsWith("https", StringComparison.OrdinalIgnoreCase);
            var authority = host[(host.IndexOf("://", StringComparison.Ordinal) + 3)..].TrimEnd('/');
            var handler = new SocketsHttpHandler();
            if (tls)
            {
                var certDir = _opt.CertPath ?? Environment.GetEnvironmentVariable("DOCKER_CERT_PATH");
                if (!string.IsNullOrEmpty(certDir))
                {
                    var client = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPemFile(
                        Path.Combine(certDir, "cert.pem"), Path.Combine(certDir, "key.pem"));
                    var ca = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(Path.Combine(certDir, "ca.pem"));
                    handler.SslOptions.ClientCertificates = [client];
                    handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    {
                        if (cert == null) return false;
                        using var chain = new System.Security.Cryptography.X509Certificates.X509Chain();
                        chain.ChainPolicy.TrustMode = System.Security.Cryptography.X509Certificates.X509ChainTrustMode.CustomRootTrust;
                        chain.ChainPolicy.CustomTrustStore.Add(ca);
                        chain.ChainPolicy.RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
                        return chain.Build(new System.Security.Cryptography.X509Certificates.X509Certificate2(cert));
                    };
                }
            }
            _http = new HttpClient(handler) { BaseAddress = new Uri($"{(tls ? "https" : "http")}://{authority}/"), Timeout = Timeout.InfiniteTimeSpan };
        }
        else throw new InvalidOperationException($"Unsupported Docker host '{host}' — use unix:///path or tcp://host:port");
    }

    public bool Configured => _opt.Enabled && (_unixPath == null || File.Exists(_unixPath));

    public async Task<string?> VersionAsync(CancellationToken ct)
    {
        if (!Configured) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        var v = await _http.GetFromJsonAsync<JsonElement>("version", Json, cts.Token);
        return v.TryGetProperty("Version", out var ver) ? ver.GetString() : "unknown";
    }

    public async Task<List<ContainerSummary>> ListContainersAsync(CancellationToken ct)
    {
        var list = await _http.GetFromJsonAsync<List<ListItem>>("containers/json?all=true", Json, ct) ?? [];
        return list.Select(c => new ContainerSummary(
            c.Id,
            (c.Names?.FirstOrDefault() ?? c.Id[..12]).TrimStart('/'),
            c.Image ?? "",
            c.State ?? "",
            c.Status ?? "",
            c.Labels ?? new Dictionary<string, string>())).ToList();
    }

    public async Task<ContainerDetails?> InspectAsync(string nameOrId, CancellationToken ct)
    {
        using var res = await _http.GetAsync($"containers/{Uri.EscapeDataString(nameOrId)}/json", ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        var c = await res.Content.ReadFromJsonAsync<InspectResult>(Json, ct) ?? throw new InvalidOperationException("Empty inspect response");
        var env = new Dictionary<string, string>();
        foreach (var kv in c.Config?.Env ?? [])
        {
            var i = kv.IndexOf('=');
            if (i > 0) env[kv[..i]] = kv[(i + 1)..];
        }
        return new ContainerDetails(
            c.Id, (c.Name ?? "").TrimStart('/'), c.Config?.Image ?? "",
            c.State?.Running == true, env, c.Config?.Labels ?? new Dictionary<string, string>())
        {
            NetworkMode = c.HostConfig?.NetworkMode ?? "",
            MemoryLimit = c.HostConfig?.Memory ?? 0,
            ImageId = c.Image ?? "",
            Networks = (c.NetworkSettings?.Networks ?? []).Select(n => new ContainerNetwork(
                n.Key, Blank(n.Value.IPAddress), Blank(n.Value.Gateway),
                [.. (n.Value.Aliases ?? []).Concat(n.Value.DNSNames ?? []).Distinct()])).ToList(),
            ExposedPorts = (c.Config?.ExposedPorts?.Keys ?? Enumerable.Empty<string>()).Select(TcpPort).OfType<int>().Order().ToList(),
            PublishedPorts = (c.NetworkSettings?.Ports ?? [])
                .SelectMany(p => (p.Value ?? []).Select(b => (port: TcpPort(p.Key), b)))
                .Where(x => x.port != null && int.TryParse(x.b.HostPort, out _))
                .Select(x => new PublishedPort(x.port!.Value, Blank(x.b.HostIp), int.Parse(x.b.HostPort!)))
                .ToList(),
        };
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    /// <summary>"5432/tcp" → 5432; other protocols → null.</summary>
    private static int? TcpPort(string key)
    {
        var parts = key.Split('/');
        return (parts.Length == 1 || parts[1] == "tcp") && int.TryParse(parts[0], out var p) ? p : null;
    }

    private ContainerDetails? _self;
    private DateTimeOffset _selfCheckedAt;

    /// <summary>
    /// ACopy's own container, when it runs in one on this Docker host — found by its hostname (the short container
    /// id unless overridden) or the container id in its mount table. Null when it cannot be found.
    /// </summary>
    public async Task<ContainerDetails?> SelfAsync(CancellationToken ct)
    {
        if (_self != null) return await InspectAsync(_self.Id, ct) ?? (_self = null);
        if (DateTimeOffset.UtcNow - _selfCheckedAt < TimeSpan.FromMinutes(1)) return null;
        _selfCheckedAt = DateTimeOffset.UtcNow;

        // The id in the mount table (resolv.conf, hostname, hosts come from /var/lib/docker/containers/<id>/) is exact;
        // the hostname is the short id unless the compose file sets one.
        var candidates = new List<string>();
        try
        {
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                         File.ReadAllText("/proc/self/mountinfo"), "/containers/([0-9a-f]{64})/"))
                candidates.Add(m.Groups[1].Value);
        }
        catch { /* not Linux */ }
        if (Environment.GetEnvironmentVariable("HOSTNAME") is { Length: > 0 } h) candidates.Add(h);
        try { candidates.Add(File.ReadAllText("/etc/hostname").Trim()); } catch { /* not Linux */ }

        foreach (var id in candidates.Where(c => c.Length > 0).Distinct())
        {
            try
            {
                if (await InspectAsync(id, ct) is { } c) return _self = c;
            }
            catch (HttpRequestException) { /* try the next candidate */ }
        }
        return null;
    }

    /// <summary>
    /// Runs <paramref name="cmd"/> inside the container, streaming stdout into <paramref name="stdout"/>
    /// and stderr into <paramref name="stderr"/>. Returns the process exit code.
    /// <para>Docker keeps an exec running when its client goes away, so when this is cancelled or fails half-way the
    /// command is stopped inside the container: it carries <paramref name="tag"/> in its environment, which its
    /// child processes inherit.</para>
    /// </summary>
    public async Task<long> ExecAsync(
        string containerId, IReadOnlyList<string> cmd, IReadOnlyDictionary<string, string> env,
        Stream stdout, StringBuilder stderr, CancellationToken ct, string? tag = null)
    {
        tag ??= $"{Guid.NewGuid():N}.";
        var started = false;
        try
        {
            return await ExecCoreAsync(containerId, cmd, env, stdout, stderr, tag, () => started = true, ct);
        }
        catch when (started)
        {
            if (await KillExecAsync(containerId, tag) is { } problem)
                stderr.Append($"\nwarning: could not stop the command inside the container: {problem}\n");
            throw;
        }
    }

    private const string ExecTag = "ACOPY_EXEC";

    /// <summary>
    /// Stops every process in the container whose environment carries a tag starting with <paramref name="tag"/>:
    /// TERM, then KILL after three seconds. Returns null, or why it could not.
    /// </summary>
    public async Task<string?> KillExecAsync(string containerId, string tag)
    {
        const string script = """
            command -v grep >/dev/null 2>&1 || { echo "no grep in the container" >&2; exit 127; }
            find_all() {
              for f in $(grep -lsF "$1" /proc/[0-9]*/environ); do
                f=${f#/proc/}; echo "${f%/environ}"
              done
            }
            P=$(find_all "$1"); [ -n "$P" ] || exit 0
            kill -TERM $P 2>/dev/null
            for i in 1 2 3 4 5 6; do
              sleep 0.5
              P=$(find_all "$1"); [ -n "$P" ] || exit 0
            done
            kill -KILL $P 2>/dev/null
            sleep 0.5
            P=$(find_all "$1"); [ -z "$P" ] || { echo "still running: $P" >&2; exit 1; }
            """;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // the host may be struggling
        var stderr = new StringBuilder();
        try
        {
            var code = await ExecCoreAsync(containerId, ["sh", "-c", script, "sh", $"{ExecTag}={tag}"], new Dictionary<string, string>(),
                Stream.Null, stderr, null, () => { }, timeout.Token);
            return code == 0 ? null : stderr.ToString().Trim();
        }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException or IOException or OperationCanceledException)
        {
            return e.Message;
        }
    }

    private async Task<long> ExecCoreAsync(
        string containerId, IReadOnlyList<string> cmd, IReadOnlyDictionary<string, string> env,
        Stream stdout, StringBuilder stderr, string? tag, Action onStart, CancellationToken ct)
    {
        var create = new
        {
            AttachStdout = true,
            AttachStderr = true,
            Tty = false,
            Cmd = cmd,
            Env = env.Select(kv => $"{kv.Key}={kv.Value}").Concat(tag == null ? [] : [$"{ExecTag}={tag}"]).ToArray(),
        };
        using var createRes = await _http.PostAsJsonAsync($"containers/{Uri.EscapeDataString(containerId)}/exec", create, Json, ct);
        if (!createRes.IsSuccessStatusCode)
            throw new InvalidOperationException($"docker exec create failed: {(int)createRes.StatusCode} {await createRes.Content.ReadAsStringAsync(ct)}");
        var execId = (await createRes.Content.ReadFromJsonAsync<JsonElement>(Json, ct)).GetProperty("Id").GetString()!;

        using var req = new HttpRequestMessage(HttpMethod.Post, $"exec/{execId}/start")
        {
            Content = JsonContent.Create(new { Detach = false, Tty = false }),
        };
        onStart();
        using var startRes = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!startRes.IsSuccessStatusCode)
            throw new InvalidOperationException($"docker exec start failed: {(int)startRes.StatusCode} {await startRes.Content.ReadAsStringAsync(ct)}");

        await using (var body = await startRes.Content.ReadAsStreamAsync(ct))
            await Demultiplex(body, stdout, stderr, ct);

        var inspect = await _http.GetFromJsonAsync<JsonElement>($"exec/{execId}/json", Json, ct);
        return inspect.TryGetProperty("ExitCode", out var code) && code.ValueKind == JsonValueKind.Number ? code.GetInt64() : -1;
    }

    /// <summary>
    /// Copies a local file into the container as <paramref name="containerDir"/>/<paramref name="name"/> (mode 0644,
    /// so non-root database processes can read it), via the archive endpoint — no tools needed in the container.
    /// </summary>
    public async Task PutFileAsync(string containerId, string localFile, string containerDir, string name, CancellationToken ct)
    {
        using var content = new TarContent(localFile, name);
        using var res = await _http.PutAsync($"containers/{Uri.EscapeDataString(containerId)}/archive?path={Uri.EscapeDataString(containerDir)}", content, ct);
        if (!res.IsSuccessStatusCode)
            throw new InvalidOperationException($"Copying the file into the container failed: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync(ct)}");
    }

    /// <summary>A tar archive with one file, written straight into the request — no second copy on disk.</summary>
    private sealed class TarContent : HttpContent
    {
        private readonly string _file;
        private readonly string _name;

        public TarContent(string file, string name)
        {
            _file = file;
            _name = name;
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-tar");
        }

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context, CancellationToken ct)
        {
            await using var writer = new System.Formats.Tar.TarWriter(stream, System.Formats.Tar.TarEntryFormat.Pax, leaveOpen: true);
            await using var data = File.OpenRead(_file);
            var entry = new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, _name)
            {
                DataStream = data,
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
                ModificationTime = DateTimeOffset.UtcNow,
            };
            await writer.WriteEntryAsync(entry, ct);
        }

        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    // ── Throwaway containers (restore checks) ──

    private const string TemporaryLabel = "acopy-temporary";

    /// <summary>
    /// Creates and starts a container without network, ports or mounts. It is labelled with
    /// <paramref name="owner"/> so that <see cref="RemoveTemporaryAsync"/> finds it after a crash.
    /// </summary>
    public async Task<string> RunTemporaryAsync(
        string image, string name, string owner, IReadOnlyDictionary<string, string> env,
        IReadOnlyList<string>? cmd, IReadOnlyList<string>? entrypoint, long memoryLimit, CancellationToken ct)
    {
        var body = new Dictionary<string, object?>
        {
            ["Image"] = image,
            ["Env"] = env.Select(kv => $"{kv.Key}={kv.Value}").ToArray(),
            ["Labels"] = new Dictionary<string, string> { [TemporaryLabel] = owner },
            ["HostConfig"] = new Dictionary<string, object>
            {
                ["NetworkMode"] = "none",
                ["Memory"] = memoryLimit,
                ["MemorySwap"] = memoryLimit * 2,
                ["CpuShares"] = 256, // a quarter of a normal container's share
            },
        };
        if (cmd != null) body["Cmd"] = cmd;
        if (entrypoint != null) body["Entrypoint"] = entrypoint;
        using var res = await _http.PostAsJsonAsync($"containers/create?name={Uri.EscapeDataString(name)}", body, ct);
        if (!res.IsSuccessStatusCode)
            throw new InvalidOperationException($"Could not create the throwaway container: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync(ct)}");
        var id = (await res.Content.ReadFromJsonAsync<JsonElement>(Json, ct)).GetProperty("Id").GetString()!;
        try
        {
            using var start = await _http.PostAsync($"containers/{id}/start", null, ct);
            if (!start.IsSuccessStatusCode)
                throw new InvalidOperationException($"Could not start the throwaway container: {(int)start.StatusCode} {await start.Content.ReadAsStringAsync(ct)}");
        }
        catch
        {
            await RemoveTemporaryAsync(owner, id);
            throw;
        }
        return id;
    }

    /// <summary>
    /// Removes throwaway containers carrying this owner's label, with their anonymous volumes: the one with
    /// <paramref name="id"/>, or all of them. Never touches any other container.
    /// </summary>
    public async Task RemoveTemporaryAsync(string owner, string? id = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var filters = Uri.EscapeDataString(JsonSerializer.Serialize(new { label = new[] { $"{TemporaryLabel}={owner}" } }));
        var list = await _http.GetFromJsonAsync<List<ListItem>>($"containers/json?all=true&filters={filters}", Json, timeout.Token) ?? [];
        foreach (var c in list.Where(c => c.Labels?.GetValueOrDefault(TemporaryLabel) == owner && (id == null || c.Id == id)))
        {
            using var res = await _http.DeleteAsync($"containers/{c.Id}?force=true&v=true", timeout.Token);
            if (!res.IsSuccessStatusCode && res.StatusCode is not (System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Conflict))
                throw new InvalidOperationException($"Could not remove the throwaway container {c.Id[..12]}: {(int)res.StatusCode}");
        }
    }

    /// <summary>The last lines a container printed.</summary>
    public async Task<string> LogsAsync(string containerId, CancellationToken ct)
    {
        using var res = await _http.GetAsync($"containers/{containerId}/logs?stdout=true&stderr=true&tail=20", HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode) return "";
        using var stdout = new MemoryStream();
        var text = new StringBuilder();
        await using var body = await res.Content.ReadAsStreamAsync(ct);
        await Demultiplex(body, stdout, text, ct);
        return Encoding.UTF8.GetString(stdout.ToArray()) + text;
    }

    /// <summary>Docker's multiplexed stream: 8-byte header [type,0,0,0,len BE32] then payload.</summary>
    internal static async Task Demultiplex(Stream body, Stream stdout, StringBuilder stderr, CancellationToken ct)
    {
        var header = new byte[8];
        var buffer = new byte[81920];
        while (true)
        {
            if (!await ReadExactly(body, header, 8, ct)) return;
            var type = header[0];
            var remaining = (int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
            while (remaining > 0)
            {
                var n = await body.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), ct);
                if (n == 0) return;
                remaining -= n;
                if (type == 1) await stdout.WriteAsync(buffer.AsMemory(0, n), ct);
                else if (stderr.Length < 64_000) stderr.Append(Encoding.UTF8.GetString(buffer, 0, n));
            }
        }
    }

    private static async Task<bool> ReadExactly(Stream s, byte[] buf, int count, CancellationToken ct)
    {
        var read = 0;
        while (read < count)
        {
            var n = await s.ReadAsync(buf.AsMemory(read, count - read), ct);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    private class ListItem
    {
        public string Id { get; set; } = "";
        public string[]? Names { get; set; }
        public string? Image { get; set; }
        public string? State { get; set; }
        public string? Status { get; set; }
        public Dictionary<string, string>? Labels { get; set; }
    }

    private class InspectResult
    {
        public string Id { get; set; } = "";
        public string? Name { get; set; }
        public string? Image { get; set; }
        public InspectConfig? Config { get; set; }
        public InspectState? State { get; set; }
        public InspectHostConfig? HostConfig { get; set; }
        public InspectNetworkSettings? NetworkSettings { get; set; }
    }

    private class InspectConfig
    {
        public string? Image { get; set; }
        public string[]? Env { get; set; }
        public Dictionary<string, string>? Labels { get; set; }
        public Dictionary<string, JsonElement>? ExposedPorts { get; set; }
    }

    private class InspectHostConfig
    {
        public string? NetworkMode { get; set; }
        public long Memory { get; set; }
    }

    private class InspectNetworkSettings
    {
        public Dictionary<string, InspectEndpoint>? Networks { get; set; }
        public Dictionary<string, List<InspectBinding>?>? Ports { get; set; }
    }

    private class InspectEndpoint
    {
        public string? IPAddress { get; set; }
        public string? Gateway { get; set; }
        public string[]? Aliases { get; set; }
        public string[]? DNSNames { get; set; }
    }

    private class InspectBinding
    {
        public string? HostIp { get; set; }
        public string? HostPort { get; set; }
    }

    private class InspectState
    {
        [JsonPropertyName("Running")] public bool Running { get; set; }
    }
}
