# HarmonyOS (OHOS) port of Octopus.Mobile — handoff notes

Everything below was established empirically on 2026-12-05 against a running HarmonyOS emulator.
Do not re-derive it; read this first.

## Goal

Ship the Octopus phone app (`src/Octopus.Mobile`, net11.0, Avalonia 12.2.1) as a HarmonyOS NEXT
HAP running on the arm64 emulator. Architecture:

```
ArkUI XComponent (ArkTS) <-> libavalonia_ohos_bridge.so (C/C++, NDK) <-> dlopen libavalonia_ohos_app.so
                                                                      (the whole .NET app, NativeAOT linux-musl-arm64)
```

- `src/Avalonia.OpenHarmony/` — vendored fork of github.com/maxinglo/Avalonia.OpenHarmony (MIT), currently
  pinned to Avalonia 12.1.6 private APIs and **failing to compile against 12.2.1**. Porting it is task #1.
  It already targets net11.0 in this copy.
- `src/Octopus.Mobile.Ohos/` — the platform head to be created (like `src/Octopus.Mobile.Android` but for OHOS):
  a NativeAOT shared library exporting the `avaoh_*` entry points, starting `MobileApp` through the backend's
  `OpenHarmonyHost`.
- `packaging/ohos/` — HAP template, cross toolchain, graphics/runtime native libs, scripts.

## Proven facts (do not re-verify)

1. **stock .NET 11 runtime works inside the app sandbox on this emulator** (HarmonyOS 7.0.0 API 26, arm64, 2in1).
   The historical seccomp `get_mempolicy` SIGSYS problem (HarmonyOS 5 era) does not occur on API 26:
   a Counter sample built with the stock `Microsoft.NETCore.App.Runtime.linux-musl-arm64` 11.x pack renders
   and handles touch fine. Therefore: keep everything net11.0, do NOT use the .NET 9 vendored OHOS runtime pack.
2. Counter sample (Avalonia 12.1.6 + net11) runs: UI renders (software rendering), taps increment the counter.
3. Plain console executables pushed to `/data/local/tmp` DO run under `hdc shell` on the emulator
   (useful for quick runtime probes, but shell context is not the app sandbox — the Counter test is the truth).

## Environment

- hdc: `/Applications/DevEco-Studio.app/Contents/sdk/default/openharmony/toolchains/hdc` (device `127.0.0.1:5555` already connected)
- DevEco root: `/Applications/DevEco-Studio.app/Contents` — SDK at `sdk/default`, native at `sdk/default/openharmony/native`
  (apiVersion 26, platformVersion 26.0.1)
- Java: `/Applications/DevEco-Studio.app/Contents/jbr/Contents/Home`
- node/ohpm/hvigor: `/Applications/DevEco-Studio.app/Contents/tools/{node/bin,ohpm/bin,hvigor/bin}`
- llvm-readelf/clang: `<native>/llvm/bin/`
- Emulator input: `hdc shell uinput -T -c <x> <y>` (physical pixels, screen is 3120x2080)
- Screenshot: `hdc shell snapshot_display -f /data/local/tmp/s.jpeg` then `hdc file recv ...`
- Launch: `hdc shell aa start -b <bundleName> -a EntryAbility`; logs: `hdc shell hilog -x`;
  crash logs: `hdc shell cat /data/log/faultlog/faultlogger/cppcrash-<bundle>-<latest>` — symbolize with
  `<native>/llvm/bin/llvm-addr2line -e libavalonia_ohos_app.so.dbg -f -C <pc-offset>`

## Build pipeline (proven end-to-end)

Managed publish (run from repo root; adjust paths):

```bash
dotnet publish <app.csproj> -c Release -r linux-musl-arm64 -o <out> \
  -p:OpenHarmonyBuild=true -p:OpenHarmonyApiLevel=26 -p:OpenHarmonyAbi=arm64-v8a \
  -p:OpenHarmonySdkRoot=/Applications/DevEco-Studio.app/Contents/sdk/default \
  -p:OpenHarmonyNativeRoot=/Applications/DevEco-Studio.app/Contents/sdk/default/openharmony/native \
  -m:1 -nr:false
```

The csproj needs (see `src/Avalonia.OpenHarmony` usage):
```
<NativeLib Condition="'$(OpenHarmonyBuild)' == 'true'">Shared</NativeLib>
<PublishAot Condition="'$(OpenHarmonyBuild)' == 'true'">true</PublishAot>
<InvariantGlobalization Condition="'$(OpenHarmonyBuild)' == 'true'">true</InvariantGlobalization>
<Import Project="<repo>/packaging/ohos/toolchain/OpenHarmonyCross.targets" Condition="'$(OpenHarmonyBuild)' == 'true'"/>
```

HAP build:

```bash
export DEVECO_SDK_HOME=/Applications/DevEco-Studio.app/Contents/sdk \
  JAVA_HOME=/Applications/DevEco-Studio.app/Contents/jbr/Contents/Home \
  HVIGOR_USER_HOME=<cache>/hvigor OHPM_HOME=<cache>/ohpm \
  PATH="/Applications/DevEco-Studio.app/Contents/tools/node/bin:/Applications/DevEco-Studio.app/Contents/tools/ohpm/bin:/Applications/DevEco-Studio.app/Contents/tools/hvigor/bin:$JAVA_HOME/bin:$PATH"
cd <staged-hap-dir> && ohpm install --all && hvigorw assembleHap --mode module -p product=default -p module=entry@default -p buildMode=debug --no-daemon
# unsigned HAP at entry/build/default/outputs/default/entry-default-unsigned.hap — installs fine on the emulator
hdc install <hap>
```

## Pitfalls already hit (each cost real time)

1. **`ExcludeAssets="all"` on SkiaSharp.NativeAssets.Linux / HarfBuzzSharp.NativeAssets.Linux prunes the whole
   transitive closure** (Avalonia.Skia/SkiaSharp managed disappear from project.assets.json) → ILC warning
   "Method ... will always throw because: Failed to load assembly 'Avalonia.Skia'" → runtime SIGABRT with
   FileNotFoundException inside OpenHarmonyHost.Run. Fix: do NOT use ExcludeAssets; reference
   `Avalonia.Skia` and `Avalonia.HarfBuzz` DIRECTLY from the app project.
2. **After any csproj or `#if` change: `rm -rf bin obj` (or the artifacts obj dir) before re-publishing** —
   the AOT cache silently goes stale and republish exits 0 without updating the .so.
   Judge by output mtime/symbols, never by exit code.
3. net11 NativeAOT prepends another `lib`: output is `liblibavalonia_ohos_app.so` when AssemblyName is
   `libavalonia_ohos_app`. Either rename when staging or set AssemblyName without the lib prefix for net11.
4. The HAP is installable unsigned on the emulator. Signing is out of scope for now.
5. Graphics libs (libSkiaSharp/libHarfBuzzSharp/freetype/fontconfig/...) come from musl linux builds whose
   DT_NEEDED is `libc.musl-aarch64.so.1`; OHOS has no such soname — they must be binary-patched to `libc.so`.
   Use the proven python port: `python3 packaging/ohos/scripts/prep_graphics.py` (edit paths inside first;
   it verifies SHA-256 of every input against the pinned lock hashes — do not silence mismatches).
   The unpatched copies that NuGet drops into the publish output MUST NOT be shipped.
6. `entry/libs/arm64-v8a/` needs: patched graphics libs (10), `libavalonia_ohos_app.so`, and for anything using
   ICU/SSL: `libicui18n.so.72 libicuuc.so.72 libssl.so.3` from `packaging/ohos/runtime-native/`.
   WARNING: libcrypto.so is NOT in that set (upstream gap) — TLS/`System.Security.Cryptography` will die at
   startup unless a musl libcrypto is added (Alpine aarch64 edge is the suggested source; verify hashes and
   patch like the others). Octopus needs TLS for the relay — this is a known open task, not a blocker for first UI.
7. `System.Net.Security.Native` is removed from linking by the cross targets (no GSS on OHOS) — already handled.
8. Linux arm64 emulator vs x86_64: this emulator is `arm64-v8a` ONLY (`hdc shell param get const.product.cpu.abilist`).

## Known 12.2.1 breakage in the backend (starting point, there may be more)

```
SurfaceTopLevel / OpenHarmonyChildWindow: ITopLevelImpl.Paint signature changed
  (now involves Action<ITopLevelImpl.PaintOptions?>)
OpenHarmonyWindowedSkia: IPlatformRenderInterface.CreateStreamGeometryBuilder(IGeometryImpl?) not implemented
```

Compare against Avalonia 12.2.1 internals in the nuget cache (`~/.nuget/packages/avalonia/12.2.1` or the repo's
restored copies) — decompile/inspect with ilspycmd or read ref assemblies. The Octopus repo pins Avalonia 12.2.1
exactly (`Directory.Packages.props`) and TKCode.Arc is compiled against that exact version — do not downgrade.

## Reference material outside the repo (do not copy in)

- `/tmp/ohos-test/Avalonia.OpenHarmony` — the upstream clone (with Counter sample that works on net9+vendored runtime)
- `/tmp/ohos-test/probe-tree` — net11 retarget of it, which built the working stock-runtime Counter
- `/tmp/ohos-test/ohos_net-opensource` — toolchain origin; docs/BUILD.md, docs/TROUBLESHOOTING.md and
  docs/UPSTREAM.md there are excellent and directly applicable (read TROUBLESHOOTING before debugging runtime issues)

## Definition of done for the first milestone

`hdc install` a HAP whose main view is the real Octopus mobile UI (demo workspace is fine — `DemoWorkspace`
requires no network), rendering correctly and responding to taps on the emulator, proven by screenshots.
TLS/relay sign-in, fonts polish, keyboard/IME and lifecycle are follow-ups.
