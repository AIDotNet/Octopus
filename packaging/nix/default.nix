{ pkgs ? import <nixpkgs> { } }:

let
  inherit (pkgs) lib stdenv;
  version = "2.0.11";
  system = stdenv.hostPlatform.system;
  releases = {
    x86_64-linux = {
      rid = "linux-x64";
      hash = "sha256-wBtGkWxAjoaiko7lJWDeEsM/Q5ozAkDjJTbs/oN3Zho=";
    };
    aarch64-linux = {
      rid = "linux-arm64";
      hash = "sha256-9NODIRpNKrw2OvpTJBQ0NCKNgkY9i8AFhcLnCBwEChc=";
    };
  };
  release = releases.${system} or (throw "Octopus desktop has no portable Linux build for ${system}");
  loader = stdenv.cc.bintools.dynamicLinker;

  # NativeAOT and AwAUI load most libraries at runtime, so DT_NEEDED alone misses them.
  libraries = with pkgs; [
    stdenv.cc.cc.lib
    zlib
    icu
    openssl
    krb5
    fontconfig
    freetype
    cairo
    glib
    gtk3
    webkitgtk_4_1
    gst_all_1.gstreamer
    gst_all_1.gst-plugins-base
    libx11
    libxext
    libxi
    libxrandr
    libxkbcommon
    wayland
    libglvnd
    vulkan-loader
  ];
in
pkgs.stdenvNoCC.mkDerivation {
  pname = "octopus-desktop-bin";
  inherit version;

  src = pkgs.fetchurl {
    url = "https://github.com/AIDotNet/Octopus/releases/download/v${version}/Octopus-${version}-${release.rid}.tar.gz";
    inherit (release) hash;
  };

  nativeBuildInputs = with pkgs; [
    patchelf
    makeWrapper
    desktop-file-utils
  ];

  dontBuild = true;
  dontStrip = true;
  # Preserve the explicit RUNPATH for dlopen, including the bundled SQLite library.
  dontPatchELF = true;

  installPhase = ''
    runHook preInstall
    app="$out/lib/octopus"
    mkdir -p "$app" "$out/bin" "$out/share/applications"
    cp -a ./. "$app/"
    chmod u+w "$app/Octopus" "$app/octopus-signal"
    patchelf --set-interpreter "${loader}" --set-rpath "$app:${lib.makeLibraryPath libraries}" "$app/Octopus"
    patchelf --set-interpreter "${loader}" "$app/octopus-signal"

    makeWrapper "$app/Octopus" "$out/bin/octopus" \
      --suffix PATH : "${lib.makeBinPath [ pkgs.libsecret pkgs.xdg-utils ]}"

    install -Dm644 ${../../src/Octopus.App/Assets/Icon/octopus.png} "$out/share/icons/hicolor/512x512/apps/octopus.png"
    install -Dm644 ${../../LICENSE} "$out/share/licenses/octopus/LICENSE"
    cat > "$out/share/applications/octopus.desktop" <<DESKTOP
    [Desktop Entry]
    Type=Application
    Name=Octopus
    Comment=Terminal and project manager
    Exec=$out/bin/octopus %u
    Icon=octopus
    Terminal=false
    Categories=Development;
    MimeType=x-scheme-handler/octopus;
    StartupWMClass=Octopus
    DESKTOP
    runHook postInstall
  '';

  doInstallCheck = stdenv.buildPlatform.canExecute stdenv.hostPlatform;
  installCheckPhase = ''
    runHook preInstallCheck
    app="$out/lib/octopus"
    test -x "$out/bin/octopus"
    test -f "$app/BuiltinSkills/octopus-plugin/SKILL.md"
    test -f "$app/BuiltinPlugins/octopus.agent-usage/plugin.json"
    for executable in Octopus octopus-signal; do
      test "$(patchelf --print-interpreter "$app/$executable")" = "${loader}"
      "${loader}" --list "$app/$executable"
    done
    "${loader}" --list "$app/libe_sqlite3.so"
    desktop-file-validate "$out/share/applications/octopus.desktop"
    runHook postInstallCheck
  '';

  meta = {
    description = "Octopus desktop development environment for coding agents";
    homepage = "https://github.com/AIDotNet/Octopus";
    license = lib.licenses.mit;
    platforms = builtins.attrNames releases;
    mainProgram = "octopus";
  };
}
