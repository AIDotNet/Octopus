using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Octopus.Plugins.Runtime.Modules;

/// <summary>
/// Streaming media transfer for channel plugins (<c>media.download</c> and <c>media.upload</c>).
/// Downloads stream directly to the Bot inbox directory (<c>~/.octopus/bots/&lt;slug&gt;/inbox/&lt;channel&gt;/&lt;yyyy-mm-dd&gt;/</c>)
/// with optional in-host decryption; the plugin only receives an opaque <c>FileRef</c> and never sees raw bytes.
/// Uploads stream from a host-authorized <c>FileRef</c> using multipart/form-data to hosts granted in <c>net.hosts</c>.
/// </summary>
public sealed class MediaModule : IPluginApiModule, IDisposable
{
    public const long DefaultMaxBytes = 50L * 1024 * 1024;
    public const long HardMaxBytes = 100L * 1024 * 1024;

    private readonly ChannelsModule _channels;
    private readonly HttpClient _client;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolveHost;
    private readonly ConcurrentDictionary<string, RegisteredMediaRef> _refs = new(StringComparer.Ordinal);

    private static readonly HttpRequestOptionsKey<IReadOnlyList<string>> HostsOptionKey = new("octopus.media.hosts");

    private sealed record RegisteredMediaRef(string PluginId, string FullPath, string RelativePath, string? MimeType);

    public MediaModule(ChannelsModule channels, Func<string, CancellationToken, Task<IPAddress[]>>? resolveHost = null)
    {
        _channels = channels;
        _resolveHost = resolveHost ?? Dns.GetHostAddressesAsync;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            Credentials = null,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = ConnectAsync,
        };
        _client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(90) };
    }

    public void Dispose() => _client.Dispose();

    public void Register(PluginApiRouter router)
    {
        router.Request("media.download", DownloadAsync);
        router.Request("media.upload", UploadAsync);
    }

    public void Reset(PluginHost plugin)
    {
        foreach (var (key, entry) in _refs)
        {
            if (string.Equals(entry.PluginId, plugin.Id, StringComparison.Ordinal))
            {
                _refs.TryRemove(key, out _);
            }
        }
    }

    /// <summary>Registers a host-owned local file so a channel plugin can stream-upload it by opaque FileRef.</summary>
    public string RegisterHostFile(string pluginId, string fullPath, string? mimeType = null)
    {
        var id = "mref_" + Guid.NewGuid().ToString("N")[..12];
        _refs[id] = new RegisteredMediaRef(pluginId, Path.GetFullPath(fullPath), Path.GetFileName(fullPath), mimeType);
        return id;
    }

    /// <summary>Looks up a downloaded FileRef path for the host runtime.</summary>
    public bool TryResolveDownloadedFile(string fileRef, out string fullPath, out string relativePath, out string? mimeType)
    {
        if (_refs.TryGetValue(fileRef, out var entry))
        {
            fullPath = entry.FullPath;
            relativePath = entry.RelativePath;
            mimeType = entry.MimeType;
            return true;
        }
        fullPath = "";
        relativePath = "";
        mimeType = null;
        return false;
    }

    private async Task<PluginReply> DownloadAsync(PluginCall call, CancellationToken cancellationToken)
    {
        call.Plugin.Grants.Require("channels");
        call.Plugin.Grants.Require("net");
        var hosts = call.Plugin.Grants.Details("net");

        var src = call.RequiredString("src");
        var url = NetModule.ParseUrl(src, hosts);
        if (NetModule.IsInternalHost(url) && !NetModule.AllowsLoopbackForHost(url.Host, hosts))
        {
            throw new PluginApiException("Io", $"{url.Host} resolves only to internal addresses.");
        }

        var maxBytes = call.Long("maxBytes") is > 0 and var reqMax
            ? Math.Min(reqMax, HardMaxBytes)
            : DefaultMaxBytes;
        var connId = call.String("connId") ?? "";
        var rawFileName = call.String("filename");
        var mimeHint = call.String("mimeType");
        var headers = call["headers"] as JsonObject;
        var decrypt = call["decrypt"] as JsonObject;

        var (inboxRoot, channelSlug) = ResolveTargetDirectory(call.Plugin, connId);
        var dateFolder = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd");
        var targetDir = Path.Combine(inboxRoot, "inbox", channelSlug, dateFolder);
        Directory.CreateDirectory(targetDir);

        var safeName = SanitizeFileName(rawFileName, url);
        var uniqueName = $"{Guid.NewGuid().ToString("N")[..8]}-{safeName}";
        var fullPath = Path.Combine(targetDir, uniqueName);
        var relativePath = Path.Combine("inbox", channelSlug, dateFolder, uniqueName).Replace('\\', '/');

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Options.Set(HostsOptionKey, hosts);
        if (headers is not null)
        {
            foreach (var (k, v) in headers)
            {
                if (v is JsonValue jv && jv.TryGetValue<string>(out var text)
                    && !k.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                    && !k.Equals("Host", StringComparison.OrdinalIgnoreCase))
                {
                    request.Headers.TryAddWithoutValidation(k, text);
                }
            }
        }

        HttpResponseMessage response;
        try
        {
            response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new PluginApiException("Io", e.Message);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new PluginApiException("Io", $"Media download failed with HTTP {(int)response.StatusCode}.");
            }
            if (response.Content.Headers.ContentLength > maxBytes)
            {
                throw new PluginApiException("TooLarge", $"Media exceeds {maxBytes} byte limit.");
            }

            var mimeType = mimeHint ?? response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            long writtenBytes;
            string sha256Hex;

            try
            {
                await using var netStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                if (decrypt is not null)
                {
                    var encrypted = await ReadBoundedBytesAsync(netStream, maxBytes, cancellationToken).ConfigureAwait(false);
                    var decrypted = DecryptBytes(encrypted, decrypt);
                    await File.WriteAllBytesAsync(fullPath, decrypted, cancellationToken).ConfigureAwait(false);
                    writtenBytes = decrypted.Length;
                    sha256Hex = Convert.ToHexStringLower(SHA256.HashData(decrypted));
                }
                else
                {
                    using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    await using var fileStream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                    var buffer = new byte[81920];
                    writtenBytes = 0;
                    int read;
                    while ((read = await netStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        writtenBytes += read;
                        if (writtenBytes > maxBytes)
                        {
                            fileStream.Close();
                            TryDelete(fullPath);
                            throw new PluginApiException("TooLarge", $"Media exceeds {maxBytes} byte limit.");
                        }
                        hasher.AppendData(buffer, 0, read);
                        await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }
                    sha256Hex = Convert.ToHexStringLower(hasher.GetHashAndReset());
                }
            }
            catch
            {
                TryDelete(fullPath);
                throw;
            }

            var refId = "mref_" + Guid.NewGuid().ToString("N")[..12];
            _refs[refId] = new RegisteredMediaRef(call.Plugin.Id, fullPath, relativePath, mimeType);
            return PluginReply.Of(new JsonObject
            {
                ["ref"] = refId,
                ["relativePath"] = relativePath,
                ["bytes"] = writtenBytes,
                ["mimeType"] = mimeType,
                ["sha256"] = sha256Hex,
                ["filename"] = safeName,
            });
        }
    }

    private async Task<PluginReply> UploadAsync(PluginCall call, CancellationToken cancellationToken)
    {
        call.Plugin.Grants.Require("channels");
        call.Plugin.Grants.Require("net");
        var hosts = call.Plugin.Grants.Details("net");

        var fileRef = call.RequiredString("fileRef");
        var urlStr = call.RequiredString("url");
        var methodName = (call.String("method") ?? "POST").ToUpperInvariant();
        var fileField = call.String("fileField") ?? "file";
        var fileNameOverride = call.String("fileName");
        var contentTypeOverride = call.String("contentType");
        var headers = call["headers"] as JsonObject;
        var form = call["form"] as JsonObject;

        string? fullPath = null;
        string? knownMime = null;
        if (_refs.TryGetValue(fileRef, out var entry) && string.Equals(entry.PluginId, call.Plugin.Id, StringComparison.Ordinal))
        {
            fullPath = entry.FullPath;
            knownMime = entry.MimeType;
        }
        else if (_channels.Bridge?.ResolveAuthorizedFile(call.Plugin, fileRef) is { } bridgePath)
        {
            fullPath = bridgePath;
        }

        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
        {
            throw new PluginApiException("NotFound", $"FileRef \"{fileRef}\" was not found or is not accessible.");
        }

        var url = NetModule.ParseUrl(urlStr, hosts);
        if (NetModule.IsInternalHost(url) && !NetModule.AllowsLoopbackForHost(url.Host, hosts))
        {
            throw new PluginApiException("Io", $"{url.Host} resolves only to internal addresses.");
        }

        using var multipart = new MultipartFormDataContent();
        if (form is not null)
        {
            foreach (var (k, v) in form)
            {
                if (v is null) continue;
                var val = v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : v.ToJsonString();
                multipart.Add(new StringContent(val), k);
            }
        }

        await using var fileStream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var streamContent = new StreamContent(fileStream);
        var effectiveMime = contentTypeOverride ?? knownMime ?? "application/octet-stream";
        if (MediaTypeHeaderValue.TryParse(effectiveMime, out var mediaType))
        {
            streamContent.Headers.ContentType = mediaType;
        }
        multipart.Add(streamContent, fileField, fileNameOverride ?? Path.GetFileName(fullPath));

        using var request = new HttpRequestMessage(new HttpMethod(methodName), url) { Content = multipart };
        request.Options.Set(HostsOptionKey, hosts);
        if (headers is not null)
        {
            foreach (var (k, v) in headers)
            {
                if (v is JsonValue jv && jv.TryGetValue<string>(out var text)
                    && !k.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                    && !k.Equals("Host", StringComparison.OrdinalIgnoreCase)
                    && !k.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    request.Headers.TryAddWithoutValidation(k, text);
                }
            }
        }

        HttpResponseMessage response;
        try
        {
            response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new PluginApiException("Io", e.Message);
        }

        using (response)
        {
            const long maxUploadResponseBytes = 4 * 1024 * 1024;
            await using var respStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var respBytes = await ReadBoundedBytesAsync(respStream, maxUploadResponseBytes, cancellationToken).ConfigureAwait(false);
            var respBody = System.Text.Encoding.UTF8.GetString(respBytes);
            var outHeaders = new JsonObject();
            foreach (var h in response.Headers.Concat(response.Content.Headers))
            {
                if (h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)) continue;
                outHeaders[h.Key.ToLowerInvariant()] = string.Join(", ", h.Value);
            }
            return PluginReply.Of(new JsonObject
            {
                ["status"] = (int)response.StatusCode,
                ["headers"] = outHeaders,
                ["body"] = respBody,
            });
        }
    }

    private (string InboxRoot, string ChannelSlug) ResolveTargetDirectory(PluginHost plugin, string connId)
    {
        if (!string.IsNullOrWhiteSpace(connId) && _channels.Bridge?.ResolveInbox(plugin, connId) is { } resolved)
        {
            return resolved;
        }
        var slug = SanitizeSlug(plugin.Id);
        return (plugin.DataDirectory, slug);
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var hosts = context.InitialRequestMessage.Options.TryGetValue(HostsOptionKey, out var h)
            ? h
            : Array.Empty<string>();
        var allowLoopback = NetModule.AllowsLoopbackForHost(context.DnsEndPoint.Host, hosts);
        var addresses = await _resolveHost(context.DnsEndPoint.Host, cancellationToken).ConfigureAwait(false);
        var usable = addresses.Where(a => !NetModule.IsInternal(a) || (allowLoopback && NetModule.IsLoopbackAddress(a))).ToArray();
        if (usable.Length == 0)
        {
            throw new HttpRequestException($"{context.DnsEndPoint.Host} resolves only to internal addresses.");
        }
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(usable, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(Stream stream, long maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + read > maxBytes)
            {
                throw new PluginApiException("TooLarge", $"Media exceeds {maxBytes} byte limit.");
            }
            ms.Write(buf, 0, read);
        }
        return ms.ToArray();
    }

    private static byte[] DecryptBytes(byte[] data, JsonObject decrypt)
    {
        var algo = (decrypt["algorithm"]?.GetValue<string>() ?? "aes-cbc").Trim().ToLowerInvariant();
        var keyB64 = decrypt["keyBase64"]?.GetValue<string>()
            ?? throw PluginApiException.Invalid("decrypt.keyBase64 is required.");
        var key = Convert.FromBase64String(keyB64);
        var blockSize = decrypt["blockSize"]?.GetValue<int>() ?? 16;

        return algo switch
        {
            "aes-ecb" or "aes-128-ecb" or "aes-256-ecb" => CryptoModule.AesEcbDecryptBytes(key, data),
            "aes-cbc" or "aes-128-cbc" or "aes-256-cbc" => CryptoModule.AesCbcDecryptBytes(
                key,
                decrypt["ivBase64"]?.GetValue<string>() is { Length: > 0 } ivB64
                    ? Convert.FromBase64String(ivB64)
                    : key.AsSpan(0, 16).ToArray(),
                data,
                blockSize),
            _ => throw PluginApiException.Invalid($"Unsupported decrypt algorithm \"{algo}\"."),
        };
    }

    private static string SanitizeFileName(string? raw, Uri url)
    {
        var candidate = !string.IsNullOrWhiteSpace(raw) ? raw.Trim() : Path.GetFileName(url.AbsolutePath);
        if (string.IsNullOrWhiteSpace(candidate)) candidate = "attachment.bin";
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(candidate.Select(c => invalid.Contains(c) || c is '/' or '\\' ? '_' : c).ToArray());
        if (clean.Length > 100) clean = clean[^100..];
        return clean is "." or ".." or "" ? "attachment.bin" : clean;
    }

    private static string SanitizeSlug(string value)
    {
        var clean = new string(value.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '-').ToArray()).Trim('-');
        return string.IsNullOrEmpty(clean) ? "channel" : clean;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
