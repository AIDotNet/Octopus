using System.Security.Cryptography.X509Certificates;
using Java.Net;
using Java.Security;
using Java.Security.Cert;
using Javax.Net.Ssl;
using Octopus.Remote.Relay;
using Xamarin.Android.Net;
using JavaX509Certificate = Java.Security.Cert.X509Certificate;

namespace Octopus.Mobile.Android;

/// <summary>
/// Builds a single cached <see cref="SSLSocketFactory"/> that delegates TLS validation to Android's default trust
/// manager first (preserving system CAs, user-installed CAs, and <c>network_security_config.xml</c>) and falls back
/// to the bundled public root CAs loaded individually as DER certificates when the platform trust store rejects a
/// chain. This protects HarmonyOS and older Android OEM ROMs (e.g. MIUI 14 / Android 12) whose Conscrypt or
/// NetworkSecurityConfig implementations lack newer roots like ISRG Root X2 or fail to parse multi-cert PEM bundles.
/// </summary>
internal static class AndroidTlsTrust
{
    private static Lazy<X509Certificate2Collection>? s_webSocketRoots;

    public static SSLSocketFactory? SocketFactory { get; private set; }

    public static void Initialize(X509Certificate2Collection bundledRoots)
    {
        if (bundledRoots.Count == 0)
        {
            return;
        }

        IX509TrustManager? primary = null;
        var defaultTmf = TrustManagerFactory.GetInstance(TrustManagerFactory.DefaultAlgorithm);
        if (defaultTmf is not null)
        {
            defaultTmf.Init((KeyStore?)null);
            primary = FindX509TrustManager(defaultTmf.GetTrustManagers());
        }

        // Build the combined system + user + bundled root store lazily off the UI thread on the first wss://
        // handshake so app startup pays no extra JNI decoding cost and ClientWebSocket can use CertificateChainPolicy
        // without setting RemoteCertificateValidationCallback (which triggers .NET 11's early SSLStreamGetCipherSuite
        // query on Android 8.1/9).
        s_webSocketRoots = new Lazy<X509Certificate2Collection>(
            () => BuildCombinedRoots(primary, bundledRoots),
            LazyThreadSafetyMode.ExecutionAndPublication);

        if (primary is null)
        {
            return;
        }

        var keyStore = KeyStore.GetInstance(KeyStore.DefaultType);
        var certFactory = CertificateFactory.GetInstance("X.509");
        if (keyStore is null || certFactory is null)
        {
            return;
        }

        keyStore.Load(null, null);
        var loaded = 0;
        for (var i = 0; i < bundledRoots.Count; i++)
        {
            try
            {
                using var derStream = new MemoryStream(bundledRoots[i].RawData, writable: false);
                var javaCert = certFactory.GenerateCertificate(derStream);
                if (javaCert is not null)
                {
                    keyStore.SetCertificateEntry($"ca_{loaded}", javaCert);
                    loaded++;
                }
            }
            catch (Exception ex)
            {
                // Skip any single root unsupported by an older device's provider rather than losing the whole bundle.
                Diagnostics.MobileDiagnostics.Warn("NET", $"Skipped bundled root CA #{i}: {ex.Message}");
            }
        }

        if (loaded == 0)
        {
            return;
        }

        var bundledTmf = TrustManagerFactory.GetInstance(TrustManagerFactory.DefaultAlgorithm);
        if (bundledTmf is null)
        {
            return;
        }

        bundledTmf.Init(keyStore);
        var fallback = FindX509TrustManager(bundledTmf.GetTrustManagers());
        if (fallback is null)
        {
            return;
        }

        var sslContext = SSLContext.GetInstance("TLS");
        if (sslContext is null)
        {
            return;
        }

        sslContext.Init(null, [new CompositeTrustManager(primary, fallback)], null);
        SocketFactory = sslContext.SocketFactory;
    }

    public static X509ChainPolicy CreateWebSocketChainPolicy() =>
        RelayHttp.CreateCustomRootsChainPolicy(s_webSocketRoots?.Value ?? []);

    private static X509Certificate2Collection BuildCombinedRoots(IX509TrustManager? primary, X509Certificate2Collection bundledRoots)
    {
        var combined = new X509Certificate2Collection();
        HashSet<string> seen = [with(StringComparer.OrdinalIgnoreCase)];

        var platformLoaded = 0;
        if (primary is not null)
        {
            try
            {
                var issuers = primary.GetAcceptedIssuers();
                if (issuers is not null)
                {
                    for (var i = 0; i < issuers.Length; i++)
                    {
                        if (TryAddJavaCertificate(issuers[i], combined, seen))
                        {
                            platformLoaded++;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Diagnostics.MobileDiagnostics.Warn("NET", $"Could not enumerate default TrustManager roots: {ex.Message}");
            }
        }

        if (platformLoaded == 0)
        {
            LoadAndroidCaStoreRoots(combined, seen);
        }

        for (var i = 0; i < bundledRoots.Count; i++)
        {
            var cert = bundledRoots[i];
            if (seen.Add(cert.Thumbprint))
            {
                combined.Add(cert);
            }
        }

        return combined;
    }

    private static void LoadAndroidCaStoreRoots(X509Certificate2Collection target, HashSet<string> seen)
    {
        try
        {
            var store = KeyStore.GetInstance("AndroidCAStore");
            if (store is null)
            {
                return;
            }

            store.Load(null, null);
            var aliases = store.Aliases();
            if (aliases is null)
            {
                return;
            }

            while (aliases.HasMoreElements)
            {
                if (aliases.NextElement()?.ToString() is { Length: > 0 } alias
                    && store.GetCertificate(alias) is JavaX509Certificate cert)
                {
                    _ = TryAddJavaCertificate(cert, target, seen);
                }
            }
        }
        catch (Exception ex)
        {
            Diagnostics.MobileDiagnostics.Warn("NET", $"Could not enumerate AndroidCAStore roots: {ex.Message}");
        }
    }

    private static bool TryAddJavaCertificate(JavaX509Certificate? issuer, X509Certificate2Collection target, HashSet<string> seen)
    {
        if (issuer is null)
        {
            return false;
        }

        try
        {
            var encoded = issuer.GetEncoded();
            if (encoded is not { Length: > 0 })
            {
                return false;
            }

            var cert = X509CertificateLoader.LoadCertificate(encoded);
            if (seen.Add(cert.Thumbprint))
            {
                target.Add(cert);
                return true;
            }

            cert.Dispose();
            return false;
        }
        catch (Exception ex)
        {
            Diagnostics.MobileDiagnostics.Warn("NET", $"Skipped platform root CA: {ex.Message}");
            return false;
        }
    }

    private static IX509TrustManager? FindX509TrustManager(ITrustManager[]? managers)
    {
        if (managers is null)
        {
            return null;
        }

        for (var i = 0; i < managers.Length; i++)
        {
            if (managers[i] is IX509TrustManager x509)
            {
                return x509;
            }
        }

        return null;
    }

    private sealed class CompositeTrustManager : X509ExtendedTrustManager
    {
        private readonly IX509TrustManager _primary;
        private readonly IX509TrustManager _fallback;

        public CompositeTrustManager(IX509TrustManager primary, IX509TrustManager fallback)
        {
            _primary = primary;
            _fallback = fallback;
        }

        public override void CheckClientTrusted(JavaX509Certificate[]? chain, string? authType) =>
            _primary.CheckClientTrusted(chain, authType);

        public override void CheckClientTrusted(JavaX509Certificate[]? chain, string? authType, Socket? socket)
        {
            if (_primary is X509ExtendedTrustManager extended)
            {
                extended.CheckClientTrusted(chain, authType, socket);
            }
            else
            {
                _primary.CheckClientTrusted(chain, authType);
            }
        }

        public override void CheckClientTrusted(JavaX509Certificate[]? chain, string? authType, SSLEngine? engine)
        {
            if (_primary is X509ExtendedTrustManager extended)
            {
                extended.CheckClientTrusted(chain, authType, engine);
            }
            else
            {
                _primary.CheckClientTrusted(chain, authType);
            }
        }

        public override void CheckServerTrusted(JavaX509Certificate[]? chain, string? authType)
        {
            try
            {
                _primary.CheckServerTrusted(chain, authType);
            }
            catch (CertificateException primaryError)
            {
                try
                {
                    _fallback.CheckServerTrusted(chain, authType);
                }
                catch (CertificateException)
                {
                    throw primaryError;
                }
            }
        }

        public override void CheckServerTrusted(JavaX509Certificate[]? chain, string? authType, Socket? socket)
        {
            try
            {
                VerifyServer(_primary, chain, authType, socket);
            }
            catch (CertificateException primaryError)
            {
                try
                {
                    VerifyServer(_fallback, chain, authType, socket);
                }
                catch (CertificateException)
                {
                    throw primaryError;
                }
            }
        }

        public override void CheckServerTrusted(JavaX509Certificate[]? chain, string? authType, SSLEngine? engine)
        {
            try
            {
                VerifyServer(_primary, chain, authType, engine);
            }
            catch (CertificateException primaryError)
            {
                try
                {
                    VerifyServer(_fallback, chain, authType, engine);
                }
                catch (CertificateException)
                {
                    throw primaryError;
                }
            }
        }

        public override JavaX509Certificate[]? GetAcceptedIssuers() =>
            _primary.GetAcceptedIssuers() ?? [];

        private static void VerifyServer(IX509TrustManager manager, JavaX509Certificate[]? chain, string? authType, Socket? socket)
        {
            if (manager is X509ExtendedTrustManager extended)
            {
                extended.CheckServerTrusted(chain, authType, socket);
            }
            else
            {
                manager.CheckServerTrusted(chain, authType);
            }
        }

        private static void VerifyServer(IX509TrustManager manager, JavaX509Certificate[]? chain, string? authType, SSLEngine? engine)
        {
            if (manager is X509ExtendedTrustManager extended)
            {
                extended.CheckServerTrusted(chain, authType, engine);
            }
            else
            {
                manager.CheckServerTrusted(chain, authType);
            }
        }
    }
}

/// <summary>
/// <see cref="AndroidMessageHandler"/> that reuses <see cref="AndroidTlsTrust.SocketFactory"/> across requests so
/// OkHttp keeps TLS connection pooling active while honoring both platform CAs and bundled fallback roots.
/// </summary>
internal sealed class BundledRootsAndroidMessageHandler : AndroidMessageHandler
{
    protected override SSLSocketFactory? ConfigureCustomSSLSocketFactory(HttpsURLConnection? connection) =>
        AndroidTlsTrust.SocketFactory;
}
