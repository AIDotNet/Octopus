using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Octopus.Platform.Windows;

/// <summary>
/// Sends Windows 10/11 desktop toast notifications via NativeAOT-safe WinRT COM (<c>ToastNotificationManager</c>)
/// using Octopus's explicit Application User Model ID (<see cref="AppUserModelId"/>).
/// <para>
/// Unpackaged Win32 apps on Windows 10/11 must register their AUMID in both a Start Menu shortcut
/// (<c>System.AppUserModel.ID</c>) and <c>HKCU\Software\Classes\AppUserModelId\&lt;AUMID&gt;</c> and declare it on the
/// process via <c>SetCurrentProcessExplicitAppUserModelID</c>; otherwise <c>WpnUserService</c> silently drops toasts
/// and omits Octopus from Windows Settings &gt; System &gt; Notifications.
/// </para>
/// </summary>
public sealed unsafe class WindowsSystemNotificationService : ISystemNotificationService, IDisposable
{
    /// <summary>Canonical AUMID shared with <c>Program.cs</c> (<c>UseAppId</c>) and <c>packaging/windows/octopus.iss</c>.</summary>
    public const string AppUserModelId = "dev.octopus.desktop";

    /// <summary>Display name registered for Windows Action Center and Windows Settings &gt; Notifications.</summary>
    public const string AppDisplayName = "Octopus";

    internal const string ToastGroup = "Octopus";

    private const int MaxActiveToasts = 32;
    private const int SOk = 0;
    private const int SFalse = 1;
    private const int ENoInterface = unchecked((int)0x80004002);
    private const int RpcEChangedMode = unchecked((int)0x80010106);
    private const uint ClsCtxInprocServer = 1;
    private const uint CoInitApartmentThreaded = 0x2;
    private const int RoInitMultithreaded = 1;
    private const uint StgmRead = 0;
    private const ushort VtLpwstr = 31;
    private const uint RegSz = 1;
    private const int KeySetValue = 0x0002;
    private const int ErrorSuccess = 0;
    private const int HandlerKindActivated = 0;
    private const int HandlerKindDismissed = 1;
    private const int HandlerKindFailed = 2;

    private static readonly IntPtr HkeyCurrentUser = new(unchecked((int)0x80000001));

    // Standard COM & WinRT IIDs.
    private static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IidIAgileObject = new("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90");
    private static readonly Guid IidIXmlDocumentIO = new("6CD0E74E-EE65-4489-9EBF-CA43E87BA637");
    private static readonly Guid IidIToastNotificationFactory = new("04124B20-82C6-4229-B109-FD9ED4662B53");
    private static readonly Guid IidIToastNotification2 = new("9DFB9FD1-143A-490E-90BF-B9FBA7132DE7");
    private static readonly Guid IidIToastNotificationManagerStatics = new("50AC103F-D235-4598-BBEF-98FE4D1A3AD4");
    private static readonly Guid IidToastActivatedHandler = new("AB54DE2D-97D9-5528-B6AD-105AFE156530");
    private static readonly Guid IidToastDismissedHandler = new("61C2402F-0ED0-5A18-AB69-59F4AA99A368");
    private static readonly Guid IidToastFailedHandler = new("95E3E803-C969-5E3A-9753-EA2AD22A9A33");

    // Windows Shell shortcut & property store CLSIDs/IIDs.
    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid IidIShellLinkW = new("000214F9-0000-0000-C000-000000000046");
    private static readonly Guid IidIPersistFile = new("0000010B-0000-0000-C000-000000000046");
    private static readonly Guid IidIPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly PropertyKey PkeyAppUserModelId = new(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5);

    private static readonly Lock VtableGate = new();
    private static void** s_handlerVtable;

    private readonly Lock _gate = new();
    private readonly LinkedList<ActiveToastEntry> _activeToasts = new();
    private long _sequence;
    private bool _initialized;
    private bool _disposed;

    public event EventHandler<string?>? Activated;

    public void Initialize()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        lock (_gate)
        {
            if (_initialized || _disposed)
            {
                return;
            }

            _initialized = true;
        }

        try
        {
            _ = SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
            EnsureRegistryRegistration(AppUserModelId, AppDisplayName, ResolveIconPath(AppContext.BaseDirectory));
            EnsureStartMenuShortcut(Environment.ProcessPath, AppUserModelId);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or IOException or UnauthorizedAccessException)
        {
            // Registration is best-effort and must never disrupt desktop startup.
        }
    }

    public void Send(string title, string body, bool playSound = true, string? actionId = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(body))
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
        }

        Initialize();

        var tag = BuildTag(Interlocked.Increment(ref _sequence));
        var xml = BuildToastXml(title, body, playSound, actionId);
        _ = TryShowToast(tag, xml, actionId);
    }

    public void Dispose()
    {
        List<ActiveToastEntry> toRelease;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            toRelease = [.. _activeToasts];
            _activeToasts.Clear();
        }

        foreach (var entry in toRelease)
        {
            entry.ReleaseToast();
        }
    }

    internal static string BuildTag(long sequence) =>
        "octo-" + sequence.ToString(CultureInfo.InvariantCulture);

    internal static string EscapeXml(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length + 16);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            switch (c)
            {
                case '&':
                    sb.Append("&amp;");
                    break;
                case '<':
                    sb.Append("&lt;");
                    break;
                case '>':
                    sb.Append("&gt;");
                    break;
                case '"':
                    sb.Append("&quot;");
                    break;
                case '\'':
                    sb.Append("&apos;");
                    break;
                default:
                    if (c >= 0x20 || c is '\t' or '\n' or '\r')
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        return sb.ToString();
    }

    internal static string BuildToastXml(string title, string body, bool playSound, string? actionId)
    {
        var sb = new StringBuilder(256);
        sb.Append("<toast");
        if (!string.IsNullOrWhiteSpace(actionId))
        {
            sb.Append(" launch=\"").Append(EscapeXml(actionId)).Append('"');
        }

        sb.Append("><visual><binding template=\"ToastGeneric\">");
        if (!string.IsNullOrEmpty(title))
        {
            sb.Append("<text>").Append(EscapeXml(title)).Append("</text>");
        }

        if (!string.IsNullOrEmpty(body))
        {
            sb.Append("<text>").Append(EscapeXml(body)).Append("</text>");
        }

        sb.Append("</binding></visual>");
        if (!playSound)
        {
            sb.Append("<audio silent=\"true\"/>");
        }

        sb.Append("</toast>");
        return sb.ToString();
    }

    /// <summary>
    /// Only manages the Start Menu shortcut when running as <c>Octopus.exe</c>; test runners and <c>dotnet.exe</c>
    /// must never create or overwrite user Start Menu entries.
    /// </summary>
    internal static bool ShouldEnsureStartMenuShortcut(string? processPath)
    {
        if (string.IsNullOrWhiteSpace(processPath))
        {
            return false;
        }

        var idx = processPath.LastIndexOfAny(['\\', '/']);
        var fileName = idx >= 0 ? processPath[(idx + 1)..] : processPath;
        return string.Equals(fileName, "Octopus.exe", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? ResolveIconPath(string? baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            return null;
        }

        var ico = Path.Combine(baseDirectory, "octopus.ico");
        if (File.Exists(ico))
        {
            return ico;
        }

        var png = Path.Combine(baseDirectory, "octopus.png");
        return File.Exists(png) ? png : null;
    }

    internal static bool ShortcutMatches(
        string? existingTargetPath,
        string? existingAumid,
        string expectedTargetPath,
        string expectedAumid)
    {
        if (string.IsNullOrWhiteSpace(existingTargetPath)
            || !string.Equals(existingAumid, expectedAumid, StringComparison.Ordinal))
        {
            return false;
        }

        var normalizedExisting = NormalizeWindowsPath(existingTargetPath);
        var normalizedExpected = NormalizeWindowsPath(expectedTargetPath);
        return string.Equals(normalizedExisting, normalizedExpected, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeWindowsPath(string path) =>
        path.Trim().Replace('/', '\\').TrimEnd('\\');

    private bool TryShowToast(string tag, string xml, string? actionId)
    {
        var xmlDoc = IntPtr.Zero;
        var xmlDocIo = IntPtr.Zero;
        var toastFactory = IntPtr.Zero;
        var toast = IntPtr.Zero;
        var toast2 = IntPtr.Zero;
        var mgrStatics = IntPtr.Zero;
        var notifier = IntPtr.Zero;
        ActiveToastEntry? entry = null;
        var keepToastAlive = false;

        try
        {
            var roHr = RoInitialize(RoInitMultithreaded);
            if (roHr < 0 && roHr != RpcEChangedMode)
            {
                return false;
            }

            if (!TryActivate("Windows.Data.Xml.Dom.XmlDocument", out xmlDoc))
            {
                return false;
            }

            if (!TryQueryInterface(xmlDoc, IidIXmlDocumentIO, out xmlDocIo))
            {
                return false;
            }

            var hXml = CreateHString(xml);
            try
            {
                // IXmlDocumentIO::LoadXml is vtable slot 6.
                var loadXml = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)(*(IntPtr**)xmlDocIo)[6];
                if (loadXml(xmlDocIo, hXml) < 0)
                {
                    return false;
                }
            }
            finally
            {
                DeleteHString(hXml);
            }

            if (!TryGetActivationFactory("Windows.UI.Notifications.ToastNotification", IidIToastNotificationFactory, out toastFactory))
            {
                return false;
            }

            // IToastNotificationFactory::CreateToastNotification is vtable slot 6.
            var createToast = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)(*(IntPtr**)toastFactory)[6];
            if (createToast(toastFactory, xmlDoc, &toast) < 0 || toast == IntPtr.Zero)
            {
                return false;
            }

            if (TryQueryInterface(toast, IidIToastNotification2, out toast2))
            {
                var hTag = CreateHString(tag);
                var hGroup = CreateHString(ToastGroup);
                try
                {
                    // IToastNotification2::put_Tag (slot 6), put_Group (slot 8).
                    var putTag = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)(*(IntPtr**)toast2)[6];
                    var putGroup = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)(*(IntPtr**)toast2)[8];
                    _ = putTag(toast2, hTag);
                    _ = putGroup(toast2, hGroup);
                }
                finally
                {
                    DeleteHString(hGroup);
                    DeleteHString(hTag);
                }
            }

            entry = new ActiveToastEntry(this, toast, actionId);
            AttachToastHandlers(toast, entry);

            if (!TryGetActivationFactory("Windows.UI.Notifications.ToastNotificationManager", IidIToastNotificationManagerStatics, out mgrStatics))
            {
                return false;
            }

            var hAumid = CreateHString(AppUserModelId);
            try
            {
                // IToastNotificationManagerStatics::CreateToastNotifierWithId is vtable slot 7.
                var createNotifier = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)(*(IntPtr**)mgrStatics)[7];
                if (createNotifier(mgrStatics, hAumid, &notifier) < 0 || notifier == IntPtr.Zero)
                {
                    return false;
                }
            }
            finally
            {
                DeleteHString(hAumid);
            }

            TrackActiveToast(entry);
            keepToastAlive = true;

            // IToastNotifier::Show is vtable slot 6.
            var show = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)(*(IntPtr**)notifier)[6];
            if (show(notifier, toast) < 0)
            {
                RemoveActiveToast(entry);
                keepToastAlive = false;
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ExternalException)
        {
            return false;
        }
        finally
        {
            if (!keepToastAlive)
            {
                if (entry is not null)
                {
                    entry.ReleaseToast();
                }
                else
                {
                    ReleaseCom(toast);
                }
            }

            ReleaseCom(notifier);
            ReleaseCom(mgrStatics);
            ReleaseCom(toast2);
            ReleaseCom(toastFactory);
            ReleaseCom(xmlDocIo);
            ReleaseCom(xmlDoc);
        }
    }

    private void TrackActiveToast(ActiveToastEntry entry)
    {
        ActiveToastEntry? evicted = null;
        lock (_gate)
        {
            if (_disposed)
            {
                evicted = entry;
            }
            else
            {
                entry.Node = _activeToasts.AddLast(entry);
                if (_activeToasts.Count > MaxActiveToasts && _activeToasts.First is { } first)
                {
                    evicted = first.Value;
                    _activeToasts.RemoveFirst();
                    evicted.Node = null;
                }
            }
        }

        evicted?.ReleaseToast();
    }

    private void RemoveActiveToast(ActiveToastEntry entry)
    {
        lock (_gate)
        {
            if (entry.Node is { List: { } list } node && ReferenceEquals(list, _activeToasts))
            {
                _activeToasts.Remove(node);
            }

            entry.Node = null;
        }

        entry.ReleaseToast();
    }

    private void HandleToastCallback(ActiveToastEntry entry, int kind)
    {
        var actionId = entry.ActionId;
        var shouldRaiseActivated = kind == HandlerKindActivated;

        _ = ThreadPool.QueueUserWorkItem(_ =>
        {
            RemoveActiveToast(entry);
            if (!shouldRaiseActivated)
            {
                return;
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }
            }

            Activated?.Invoke(this, actionId);
        });
    }

    private static void AttachToastHandlers(IntPtr toast, ActiveToastEntry entry)
    {
        var vtable = EnsureHandlerVtable();
        if (vtable is null)
        {
            return;
        }

        // IToastNotification: add_Dismissed (slot 9), add_Activated (slot 11), add_Failed (slot 13).
        var addDismissed = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, long*, int>)(*(IntPtr**)toast)[9];
        var addActivated = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, long*, int>)(*(IntPtr**)toast)[11];
        var addFailed = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, long*, int>)(*(IntPtr**)toast)[13];

        var activatedHandler = AllocateHandler(vtable, entry, HandlerKindActivated);
        try
        {
            long token;
            if (addActivated(toast, (IntPtr)activatedHandler, &token) >= 0)
            {
                entry.ActivatedToken = token;
            }
        }
        finally
        {
            ReleaseCom((IntPtr)activatedHandler);
        }

        var dismissedHandler = AllocateHandler(vtable, entry, HandlerKindDismissed);
        try
        {
            long token;
            if (addDismissed(toast, (IntPtr)dismissedHandler, &token) >= 0)
            {
                entry.DismissedToken = token;
            }
        }
        finally
        {
            ReleaseCom((IntPtr)dismissedHandler);
        }

        var failedHandler = AllocateHandler(vtable, entry, HandlerKindFailed);
        try
        {
            long token;
            if (addFailed(toast, (IntPtr)failedHandler, &token) >= 0)
            {
                entry.FailedToken = token;
            }
        }
        finally
        {
            ReleaseCom((IntPtr)failedHandler);
        }
    }

    private static ToastHandlerObject* AllocateHandler(void** vtable, ActiveToastEntry entry, int kind)
    {
        var obj = (ToastHandlerObject*)NativeMemory.AllocZeroed((nuint)sizeof(ToastHandlerObject));
        obj->Vtbl = vtable;
        obj->RefCount = 1;
        obj->StateHandle = GCHandle.ToIntPtr(GCHandle.Alloc(entry));
        obj->Kind = kind;
        return obj;
    }

    private static void** EnsureHandlerVtable()
    {
        if (s_handlerVtable is not null)
        {
            return s_handlerVtable;
        }

        lock (VtableGate)
        {
            if (s_handlerVtable is not null)
            {
                return s_handlerVtable;
            }

            var vtable = (void**)NativeMemory.AllocZeroed(4 * (nuint)sizeof(void*));
            vtable[0] = (delegate* unmanaged[Stdcall]<ToastHandlerObject*, Guid*, IntPtr*, int>)&HandlerQueryInterface;
            vtable[1] = (delegate* unmanaged[Stdcall]<ToastHandlerObject*, uint>)&HandlerAddRef;
            vtable[2] = (delegate* unmanaged[Stdcall]<ToastHandlerObject*, uint>)&HandlerRelease;
            vtable[3] = (delegate* unmanaged[Stdcall]<ToastHandlerObject*, IntPtr, IntPtr, int>)&HandlerInvoke;
            s_handlerVtable = vtable;
            return vtable;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int HandlerQueryInterface(ToastHandlerObject* self, Guid* riid, IntPtr* ppv)
    {
        if (ppv is null)
        {
            return ENoInterface;
        }

        *ppv = IntPtr.Zero;
        if (self is null || riid is null)
        {
            return ENoInterface;
        }

        var requested = *riid;
        var expected = self->Kind switch
        {
            HandlerKindActivated => IidToastActivatedHandler,
            HandlerKindDismissed => IidToastDismissedHandler,
            HandlerKindFailed => IidToastFailedHandler,
            _ => Guid.Empty,
        };

        if (requested == IidIUnknown || requested == IidIAgileObject || requested == expected)
        {
            *ppv = (IntPtr)self;
            _ = Interlocked.Increment(ref self->RefCount);
            return SOk;
        }

        return ENoInterface;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint HandlerAddRef(ToastHandlerObject* self) =>
        self is null ? 0 : (uint)Interlocked.Increment(ref self->RefCount);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint HandlerRelease(ToastHandlerObject* self)
    {
        if (self is null)
        {
            return 0;
        }

        var remaining = Interlocked.Decrement(ref self->RefCount);
        if (remaining <= 0)
        {
            var handlePtr = Interlocked.Exchange(ref self->StateHandle, IntPtr.Zero);
            if (handlePtr != IntPtr.Zero)
            {
                GCHandle.FromIntPtr(handlePtr).Free();
            }

            NativeMemory.Free(self);
            return 0;
        }

        return (uint)remaining;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int HandlerInvoke(ToastHandlerObject* self, IntPtr sender, IntPtr args)
    {
        if (self is null)
        {
            return SOk;
        }

        var handlePtr = Volatile.Read(ref self->StateHandle);
        if (handlePtr != IntPtr.Zero && GCHandle.FromIntPtr(handlePtr).Target is ActiveToastEntry entry)
        {
            entry.Owner.HandleToastCallback(entry, self->Kind);
        }

        return SOk;
    }

    private static void EnsureRegistryRegistration(string aumid, string displayName, string? iconPath)
    {
        var subKey = $@"Software\Classes\AppUserModelId\{aumid}";
        if (RegCreateKeyExW(HkeyCurrentUser, subKey, 0, null, 0, KeySetValue, IntPtr.Zero, out var key, out _) != ErrorSuccess)
        {
            return;
        }

        try
        {
            SetRegistryString(key, "DisplayName", displayName);
            SetRegistryString(key, "IconBackgroundColor", "0");
            if (!string.IsNullOrWhiteSpace(iconPath))
            {
                SetRegistryString(key, "IconUri", iconPath);
            }
        }
        finally
        {
            _ = RegCloseKey(key);
        }
    }

    private static void SetRegistryString(IntPtr key, string name, string value)
    {
        var byteCount = (uint)((value.Length + 1) * sizeof(char));
        fixed (char* pName = name)
        fixed (char* pValue = value)
        {
            _ = RegSetValueExW(key, pName, 0, RegSz, pValue, byteCount);
        }
    }

    private static void EnsureStartMenuShortcut(string? processPath, string aumid)
    {
        if (!ShouldEnsureStartMenuShortcut(processPath) || string.IsNullOrWhiteSpace(processPath))
        {
            return;
        }

        var coHr = CoInitializeEx(IntPtr.Zero, CoInitApartmentThreaded);
        var shouldUninitialize = coHr is SOk or SFalse;
        if (coHr < 0 && coHr != RpcEChangedMode)
        {
            return;
        }

        try
        {
            // If an all-users Start Menu shortcut already matches this executable and AUMID, do not duplicate it per user.
            var commonPrograms = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
            if (!string.IsNullOrWhiteSpace(commonPrograms))
            {
                var commonShortcut = Path.Combine(commonPrograms, "Octopus.lnk");
                if (File.Exists(commonShortcut)
                    && TryReadShortcutInfo(commonShortcut, out var commonTarget, out var commonAumid)
                    && ShortcutMatches(commonTarget, commonAumid, processPath, aumid))
                {
                    return;
                }
            }

            var userPrograms = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            if (string.IsNullOrWhiteSpace(userPrograms))
            {
                return;
            }

            var userShortcut = Path.Combine(userPrograms, "Octopus.lnk");
            if (File.Exists(userShortcut)
                && TryReadShortcutInfo(userShortcut, out var existingTarget, out var existingAumid)
                && ShortcutMatches(existingTarget, existingAumid, processPath, aumid))
            {
                return;
            }

            Directory.CreateDirectory(userPrograms);
            _ = TryWriteShortcut(userShortcut, processPath, aumid);
        }
        finally
        {
            if (shouldUninitialize)
            {
                CoUninitialize();
            }
        }
    }

    private static bool TryReadShortcutInfo(string shortcutPath, out string? targetPath, out string? aumid)
    {
        targetPath = null;
        aumid = null;
        var shellLink = IntPtr.Zero;
        var persistFile = IntPtr.Zero;
        var propStore = IntPtr.Zero;
        try
        {
            var clsid = ClsidShellLink;
            var iid = IidIShellLinkW;
            if (CoCreateInstance(&clsid, IntPtr.Zero, ClsCtxInprocServer, &iid, &shellLink) < 0 || shellLink == IntPtr.Zero)
            {
                return false;
            }

            if (!TryQueryInterface(shellLink, IidIPersistFile, out persistFile))
            {
                return false;
            }

            fixed (char* pShortcut = shortcutPath)
            {
                // IPersistFile::Load is vtable slot 5.
                var load = (delegate* unmanaged[Stdcall]<IntPtr, char*, uint, int>)(*(IntPtr**)persistFile)[5];
                if (load(persistFile, pShortcut, StgmRead) < 0)
                {
                    return false;
                }
            }

            var buffer = stackalloc char[1024];
            // IShellLinkW::GetPath is vtable slot 3.
            var getPath = (delegate* unmanaged[Stdcall]<IntPtr, char*, int, IntPtr, uint, int>)(*(IntPtr**)shellLink)[3];
            if (getPath(shellLink, buffer, 1024, IntPtr.Zero, 0) >= 0)
            {
                targetPath = Marshal.PtrToStringUni((IntPtr)buffer);
            }

            if (TryQueryInterface(shellLink, IidIPropertyStore, out propStore))
            {
                var key = PkeyAppUserModelId;
                var pv = default(PropVariant);
                try
                {
                    // IPropertyStore::GetValue is vtable slot 5.
                    var getValue = (delegate* unmanaged[Stdcall]<IntPtr, PropertyKey*, PropVariant*, int>)(*(IntPtr**)propStore)[5];
                    if (getValue(propStore, &key, &pv) >= 0 && pv.Vt == VtLpwstr && pv.Ptr != IntPtr.Zero)
                    {
                        aumid = Marshal.PtrToStringUni(pv.Ptr);
                    }
                }
                finally
                {
                    _ = PropVariantClear(&pv);
                }
            }

            return true;
        }
        finally
        {
            ReleaseCom(propStore);
            ReleaseCom(persistFile);
            ReleaseCom(shellLink);
        }
    }

    private static bool TryWriteShortcut(string shortcutPath, string executablePath, string aumid)
    {
        var shellLink = IntPtr.Zero;
        var propStore = IntPtr.Zero;
        var persistFile = IntPtr.Zero;
        try
        {
            var clsid = ClsidShellLink;
            var iid = IidIShellLinkW;
            if (CoCreateInstance(&clsid, IntPtr.Zero, ClsCtxInprocServer, &iid, &shellLink) < 0 || shellLink == IntPtr.Zero)
            {
                return false;
            }

            fixed (char* pExe = executablePath)
            {
                // IShellLinkW::SetPath is vtable slot 20.
                var setPath = (delegate* unmanaged[Stdcall]<IntPtr, char*, int>)(*(IntPtr**)shellLink)[20];
                if (setPath(shellLink, pExe) < 0)
                {
                    return false;
                }

                // IShellLinkW::SetIconLocation is vtable slot 17.
                var setIcon = (delegate* unmanaged[Stdcall]<IntPtr, char*, int, int>)(*(IntPtr**)shellLink)[17];
                _ = setIcon(shellLink, pExe, 0);
            }

            var workDir = Path.GetDirectoryName(executablePath);
            if (!string.IsNullOrWhiteSpace(workDir))
            {
                fixed (char* pDir = workDir)
                {
                    // IShellLinkW::SetWorkingDirectory is vtable slot 9.
                    var setWorkingDir = (delegate* unmanaged[Stdcall]<IntPtr, char*, int>)(*(IntPtr**)shellLink)[9];
                    _ = setWorkingDir(shellLink, pDir);
                }
            }

            fixed (char* pDesc = AppDisplayName)
            {
                // IShellLinkW::SetDescription is vtable slot 7.
                var setDescription = (delegate* unmanaged[Stdcall]<IntPtr, char*, int>)(*(IntPtr**)shellLink)[7];
                _ = setDescription(shellLink, pDesc);
            }

            if (!TryQueryInterface(shellLink, IidIPropertyStore, out propStore))
            {
                return false;
            }

            var key = PkeyAppUserModelId;
            fixed (char* pAumid = aumid)
            {
                var pv = new PropVariant
                {
                    Vt = VtLpwstr,
                    Ptr = (IntPtr)pAumid,
                };
                // IPropertyStore::SetValue (slot 6), Commit (slot 7).
                var setValue = (delegate* unmanaged[Stdcall]<IntPtr, PropertyKey*, PropVariant*, int>)(*(IntPtr**)propStore)[6];
                var commit = (delegate* unmanaged[Stdcall]<IntPtr, int>)(*(IntPtr**)propStore)[7];
                if (setValue(propStore, &key, &pv) < 0 || commit(propStore) < 0)
                {
                    return false;
                }
            }

            if (!TryQueryInterface(shellLink, IidIPersistFile, out persistFile))
            {
                return false;
            }

            fixed (char* pShortcut = shortcutPath)
            {
                // IPersistFile::Save is vtable slot 6.
                var save = (delegate* unmanaged[Stdcall]<IntPtr, char*, int, int>)(*(IntPtr**)persistFile)[6];
                return save(persistFile, pShortcut, 1) >= 0;
            }
        }
        finally
        {
            ReleaseCom(persistFile);
            ReleaseCom(propStore);
            ReleaseCom(shellLink);
        }
    }

    private static IntPtr CreateHString(string value)
    {
        IntPtr h;
        fixed (char* p = value)
        {
            var hr = WindowsCreateString(p, (uint)value.Length, &h);
            return hr >= 0 ? h : IntPtr.Zero;
        }
    }

    private static void DeleteHString(IntPtr h)
    {
        if (h != IntPtr.Zero)
        {
            _ = WindowsDeleteString(h);
        }
    }

    private static bool TryActivate(string activatableClassId, out IntPtr instance)
    {
        instance = IntPtr.Zero;
        var h = CreateHString(activatableClassId);
        if (h == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            IntPtr ptr;
            var hr = RoActivateInstance(h, &ptr);
            if (hr >= 0 && ptr != IntPtr.Zero)
            {
                instance = ptr;
                return true;
            }

            return false;
        }
        finally
        {
            DeleteHString(h);
        }
    }

    private static bool TryGetActivationFactory(string activatableClassId, Guid iid, out IntPtr factory)
    {
        factory = IntPtr.Zero;
        var h = CreateHString(activatableClassId);
        if (h == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            IntPtr ptr;
            var hr = RoGetActivationFactory(h, &iid, &ptr);
            if (hr >= 0 && ptr != IntPtr.Zero)
            {
                factory = ptr;
                return true;
            }

            return false;
        }
        finally
        {
            DeleteHString(h);
        }
    }

    private static bool TryQueryInterface(IntPtr unk, Guid iid, out IntPtr result)
    {
        result = IntPtr.Zero;
        if (unk == IntPtr.Zero)
        {
            return false;
        }

        var qi = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)(*(IntPtr**)unk)[0];
        IntPtr ptr;
        if (qi(unk, &iid, &ptr) >= 0 && ptr != IntPtr.Zero)
        {
            result = ptr;
            return true;
        }

        return false;
    }

    private static void ReleaseCom(IntPtr unk)
    {
        if (unk == IntPtr.Zero)
        {
            return;
        }

        var rel = (delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)unk)[2];
        _ = rel(unk);
    }

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RegCreateKeyExW(
        IntPtr hKey,
        string lpSubKey,
        uint reserved,
        string? lpClass,
        uint dwOptions,
        int samDesired,
        IntPtr lpSecurityAttributes,
        out IntPtr phkResult,
        out uint lpdwDisposition);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RegSetValueExW(
        IntPtr hKey,
        char* lpValueName,
        uint reserved,
        uint dwType,
        char* lpData,
        uint cbData);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RegCloseKey(IntPtr hKey);

    [DllImport("ole32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CoCreateInstance(
        Guid* rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        Guid* riid,
        IntPtr* ppv);

    [DllImport("ole32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int PropVariantClear(PropVariant* pvar);

    [DllImport("combase.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RoInitialize(int initType);

    [DllImport("combase.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int WindowsCreateString(char* sourceString, uint length, IntPtr* hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RoActivateInstance(IntPtr activatableClassId, IntPtr* instance);

    [DllImport("combase.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, Guid* iid, IntPtr* factory);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PropertyKey(Guid fmtid, uint pid)
    {
        public readonly Guid Fmtid = fmtid;
        public readonly uint Pid = pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public IntPtr Ptr;
        public IntPtr Padding;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ToastHandlerObject
    {
        public void** Vtbl;
        public int RefCount;
        public IntPtr StateHandle;
        public int Kind;
    }

    private sealed class ActiveToastEntry(WindowsSystemNotificationService owner, IntPtr toast, string? actionId)
    {
        private IntPtr _toast = toast;

        public WindowsSystemNotificationService Owner { get; } = owner;

        public string? ActionId { get; } = actionId;

        public LinkedListNode<ActiveToastEntry>? Node { get; set; }

        public long? ActivatedToken { get; set; }

        public long? DismissedToken { get; set; }

        public long? FailedToken { get; set; }

        public void ReleaseToast()
        {
            var toast = Interlocked.Exchange(ref _toast, IntPtr.Zero);
            if (toast == IntPtr.Zero)
            {
                return;
            }

            try
            {
                if (DismissedToken is { } dismissed)
                {
                    var removeDismissed = (delegate* unmanaged[Stdcall]<IntPtr, long, int>)(*(IntPtr**)toast)[10];
                    _ = removeDismissed(toast, dismissed);
                }

                if (ActivatedToken is { } activated)
                {
                    var removeActivated = (delegate* unmanaged[Stdcall]<IntPtr, long, int>)(*(IntPtr**)toast)[12];
                    _ = removeActivated(toast, activated);
                }

                if (FailedToken is { } failed)
                {
                    var removeFailed = (delegate* unmanaged[Stdcall]<IntPtr, long, int>)(*(IntPtr**)toast)[14];
                    _ = removeFailed(toast, failed);
                }
            }
            finally
            {
                ReleaseCom(toast);
            }
        }
    }
}
