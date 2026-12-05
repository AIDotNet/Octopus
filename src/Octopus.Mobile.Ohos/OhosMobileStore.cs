using System.Security.Cryptography;
using System.Text;
using Octopus.Mobile.Remote;

namespace Octopus.Mobile.Ohos;

/// <summary>
/// HarmonyOS 密钥加解密抽象接缝。
/// 当前默认实现为应用私有沙箱落盘的 AES-256-GCM 加密（<see cref="FileBackedAesGcmSecretCipher"/>）；
/// 后续 ArkTS/NDK 桥暴露 HarmonyOS HUKS（<c>OH_Huks_GenerateKeyItem</c> / <c>OH_Huks_Encrypt</c> /
/// <c>OH_Huks_Decrypt</c>）或 Asset Store Kit 后，仅需替换此实现即可无缝迁移至硬件密钥库，无需改动调用方。
/// </summary>
internal interface IOhosSecretCipher
{
    byte[] Encrypt(string secretName, ReadOnlySpan<byte> plaintext);

    byte[]? Decrypt(string secretName, ReadOnlySpan<byte> sealedData);
}

/// <summary>
/// 基于应用沙箱私有主密钥（0600 权限 + 原子写入）的 AES-256-GCM 加密实现。
/// 每条密文格式：<c>[version:1][nonce:12][tag:16][ciphertext:N]</c>，并将 <c>secretName</c> 绑定为 AAD，
/// 防止不同密钥文件被替换混用。
/// </summary>
internal sealed class FileBackedAesGcmSecretCipher(string secretsDirectory) : IOhosSecretCipher
{
    private const byte FormatVersion = 1;
    private const int KeySizeBytes = 32;
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    private const int HeaderSizeBytes = 1 + NonceSizeBytes + TagSizeBytes;
    private const string MasterKeyFileName = ".master.key";

    private readonly string _masterKeyPath = Path.Combine(secretsDirectory, MasterKeyFileName);
    private readonly Lock _gate = new();
    private byte[]? _cachedKey;

    public byte[] Encrypt(string secretName, ReadOnlySpan<byte> plaintext)
    {
        var key = GetOrCreateMasterKey();
        var associatedData = Encoding.UTF8.GetBytes(secretName);
        var sealedData = new byte[HeaderSizeBytes + plaintext.Length];
        sealedData[0] = FormatVersion;

        var nonce = sealedData.AsSpan(1, NonceSizeBytes);
        var tag = sealedData.AsSpan(1 + NonceSizeBytes, TagSizeBytes);
        var ciphertext = sealedData.AsSpan(HeaderSizeBytes);
        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(key, TagSizeBytes);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
        return sealedData;
    }

    public byte[]? Decrypt(string secretName, ReadOnlySpan<byte> sealedData)
    {
        if (sealedData.Length < HeaderSizeBytes || sealedData[0] != FormatVersion)
        {
            return null;
        }

        var key = TryLoadMasterKey();
        if (key is null)
        {
            return null;
        }

        var associatedData = Encoding.UTF8.GetBytes(secretName);
        var nonce = sealedData.Slice(1, NonceSizeBytes);
        var tag = sealedData.Slice(1 + NonceSizeBytes, TagSizeBytes);
        var ciphertext = sealedData.Slice(HeaderSizeBytes);
        var plaintext = new byte[ciphertext.Length];

        try
        {
            using var aes = new AesGcm(key, TagSizeBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
            return plaintext;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private byte[]? TryLoadMasterKey()
    {
        lock (_gate)
        {
            if (_cachedKey is not null)
            {
                return _cachedKey;
            }

            if (!File.Exists(_masterKeyPath))
            {
                return null;
            }

            try
            {
                var bytes = File.ReadAllBytes(_masterKeyPath);
                if (bytes.Length != KeySizeBytes)
                {
                    return null;
                }

                _cachedKey = bytes;
                return _cachedKey;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    private byte[] GetOrCreateMasterKey()
    {
        lock (_gate)
        {
            if (_cachedKey is not null)
            {
                return _cachedKey;
            }

            if (File.Exists(_masterKeyPath))
            {
                var existing = File.ReadAllBytes(_masterKeyPath);
                if (existing.Length == KeySizeBytes)
                {
                    OhosMobileStore.TryRestrictFilePermissions(_masterKeyPath);
                    _cachedKey = existing;
                    return _cachedKey;
                }
            }

            var generated = RandomNumberGenerator.GetBytes(KeySizeBytes);
            OhosMobileStore.WriteFileAtomically(_masterKeyPath, generated);
            _cachedKey = generated;
            return _cachedKey;
        }
    }
}

/// <summary>
/// HarmonyOS 持久化密钥与数据存储实现：将设备密钥、Relay 登录会话等敏感信息加密落盘在应用沙箱
/// <c>DataDirectory/secrets/</c> 下，强制 0600 权限与临时文件原子替换写入。
/// </summary>
/// <remarks>
/// TODO(ohos-huks): 待 HarmonyOS NDK/ArkTS 桥接层暴露 HUKS（<c>@kit.UniversalKeystoreKit</c> /
/// <c>libhuks_ndk.z.so</c>）或 Asset Store Kit 后，实现新的 <see cref="IOhosSecretCipher"/> 并注入此处，
/// 同时保留旧格式读取回退以完成平滑迁移。
/// </remarks>
internal sealed class OhosMobileStore : IMobileStore
{
    private const string SecretsFolderName = "secrets";
    private readonly string _secretsDirectory;
    private readonly IOhosSecretCipher _cipher;
    private readonly Lock _gate = new();

    public OhosMobileStore(string dataDirectory, IOhosSecretCipher? cipher = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        DataDirectory = dataDirectory;
        _secretsDirectory = Path.Combine(dataDirectory, SecretsFolderName);
        _cipher = cipher ?? new FileBackedAesGcmSecretCipher(_secretsDirectory);
        EnsureSecureDirectory(_secretsDirectory);
    }

    public string DataDirectory { get; }

    public Task<string?> GetSecretAsync(string name)
    {
        var path = ResolveSecretPath(name);
        return Task.Run(() =>
        {
            lock (_gate)
            {
                if (!File.Exists(path))
                {
                    return null;
                }

                byte[] sealedBytes;
                try
                {
                    sealedBytes = File.ReadAllBytes(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return null;
                }

                var plaintext = _cipher.Decrypt(name, sealedBytes);
                return plaintext is null ? null : Encoding.UTF8.GetString(plaintext);
            }
        });
    }

    public Task SetSecretAsync(string name, string? value)
    {
        var path = ResolveSecretPath(name);
        return Task.Run(() =>
        {
            lock (_gate)
            {
                if (value is null)
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }

                    return;
                }

                EnsureSecureDirectory(_secretsDirectory);
                var sealedBytes = _cipher.Encrypt(name, Encoding.UTF8.GetBytes(value));
                WriteFileAtomically(path, sealedBytes);
            }
        });
    }

    private string ResolveSecretPath(string name)
    {
        if (string.IsNullOrWhiteSpace(name)
            || name is "." or ".."
            || name.StartsWith('.')
            || name.IndexOfAny(['/', '\\', '\0']) >= 0)
        {
            throw new ArgumentException("Invalid secret name.", nameof(name));
        }

        return Path.Combine(_secretsDirectory, name + ".bin");
    }

    internal static void EnsureSecureDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(
                    directory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
            }
        }
    }

    internal static void WriteFileAtomically(string path, ReadOnlySpan<byte> content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            EnsureSecureDirectory(directory);
        }

        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var stream = new FileStream(tempPath, options))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            TryRestrictFilePermissions(tempPath);
            File.Move(tempPath, path, overwrite: true);
            TryRestrictFilePermissions(path);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }

            throw;
        }
    }

    internal static void TryRestrictFilePermissions(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
        }
    }
}
