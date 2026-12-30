using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Agents.Providers;

public enum TakeoverMode
{
    SingleProvider = 0,
    UnifiedGateway = 1,
}

public sealed record AgentTakeover(
    string AgentId,
    string ProviderId,
    ProviderProtocol Protocol,
    string ModelId,
    TakeoverMode Mode = TakeoverMode.SingleProvider,
    Dictionary<string, string>? SlotModels = null,
    List<string>? ExposedProviderIds = null);
internal sealed record TakeoverEntry(AgentTakeover Binding, string Token, List<ManagedConfig> Configs);
internal sealed record TakeoverDocument(int Port, List<TakeoverEntry> Entries, List<PendingFile>? Pending = null);

[JsonSerializable(typeof(TakeoverDocument))]
internal sealed partial class TakeoverJsonContext : JsonSerializerContext;

/// <summary>
/// Native settings can contain the user's previous credentials. Only a small wrapping key fits all keychains;
/// the authenticated recovery document stays local and is not part of a settings export.
/// </summary>
internal sealed class TakeoverStore(IAppPaths paths, ISecretStore secrets)
{
    private const string Service = "Octopus/provider-gateway";
    private const string KeyName = "client-config-v1";
    private readonly string _file = Path.Combine(paths.DataDirectory, "provider-gateway", "takeovers.dat");
    public bool Exists => File.Exists(_file);

    private async Task<byte[]> KeyAsync(bool create, CancellationToken cancellationToken)
    {
        if (!secrets.IsAvailable) throw new NotSupportedException();
        var saved = await secrets.GetAsync(Service, KeyName, cancellationToken).ConfigureAwait(false);
        if (saved is null && create)
        {
            saved = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            await secrets.SetAsync(Service, KeyName, saved, cancellationToken).ConfigureAwait(false);
        }
        return saved is null ? throw new CryptographicException() : Convert.FromBase64String(saved);
    }

    public async Task<TakeoverDocument> LoadAsync(CancellationToken cancellationToken)
    {
        if (!Exists) return new TakeoverDocument(0, []);
        var bytes = await File.ReadAllBytesAsync(_file, cancellationToken).ConfigureAwait(false);
        if (bytes.Length < 28) throw new InvalidDataException();
        var key = await KeyAsync(false, cancellationToken).ConfigureAwait(false);
        var data = new byte[bytes.Length - 28];
        try
        {
            using var cipher = new AesGcm(key, 16);
            cipher.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), data, "octopus-takeover-v1"u8);
            return JsonSerializer.Deserialize(data, TakeoverJsonContext.Default.TakeoverDocument) ?? throw new InvalidDataException();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private void Save(TakeoverDocument document, byte[] key)
    {
        if (document.Entries.Count == 0 && document.Pending is null)
        {
            File.Delete(_file);
            return;
        }
        var data = JsonSerializer.SerializeToUtf8Bytes(document, TakeoverJsonContext.Default.TakeoverDocument);
        try
        {
            var bytes = new byte[28 + data.Length];
            RandomNumberGenerator.Fill(bytes.AsSpan(0, 12));
            using var cipher = new AesGcm(key, 16);
            cipher.Encrypt(bytes.AsSpan(0, 12), data, bytes.AsSpan(28), bytes.AsSpan(12, 16), "octopus-takeover-v1"u8);
            AtomicFile.WriteAllBytes(_file, bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    public async Task RecoverAsync(TakeoverDocument previous, CancellationToken cancellationToken)
    {
        if (previous.Pending is not { } files) return;
        var key = await KeyAsync(false, cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var file in files.AsEnumerable().Reverse()) ClientConfigPlan.Write(file, undo: true);
            Save(previous with { Pending = null }, key);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public async Task CommitAsync(TakeoverDocument previous, TakeoverDocument next, List<PendingFile> changes, CancellationToken cancellationToken)
    {
        var key = await KeyAsync(!Exists, cancellationToken).ConfigureAwait(false);
        try
        {
            // A crash between two file replacements must not leave a half-configured client.
            Save(previous with { Pending = changes }, key);
            var written = 0;
            try
            {
                foreach (var file in changes)
                {
                    ClientConfigPlan.Write(file, undo: false);
                    written++;
                    if (ClientConfigFile.Read(file.File) != file.After) throw new IOException("Client configuration verification failed.");
                }
                Save(next, key);
            }
            catch
            {
                while (written > 0) ClientConfigPlan.Write(changes[--written], undo: true);
                Save(previous, key);
                throw;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
