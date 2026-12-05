#!/usr/bin/env bash
set -euo pipefail

# End-to-end HarmonyOS NEXT (arm64-v8a) build, stage, assemble, install, and optional launch pipeline
# for Octopus.Mobile.Ohos. Follows packaging/ohos/PORTING-NOTES.md.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
OHOS_DIR="$(cd "${SCRIPT_DIR}/.." && pwd -P)"
REPO_ROOT="$(cd "${OHOS_DIR}/../.." && pwd -P)"

DEVECO_ROOT="${DEVECO_ROOT:-/Applications/DevEco-Studio.app/Contents}"
OHOS_SDK_ROOT="${OHOS_SDK_ROOT:-${DEVECO_ROOT}/sdk/default}"
OHOS_NATIVE_ROOT="${OHOS_NATIVE_ROOT:-${OHOS_SDK_ROOT}/openharmony/native}"
HDC="${HDC:-${OHOS_SDK_ROOT}/openharmony/toolchains/hdc}"
JAVA_HOME="${JAVA_HOME:-${DEVECO_ROOT}/jbr/Contents/Home}"
NUGET_ROOT="${NUGET_PACKAGES:-${HOME}/.nuget/packages}"

API_LEVEL="${OHOS_API_LEVEL:-26}"
ABI="arm64-v8a"
RID="linux-musl-arm64"
BUILD_MODE="${OHOS_BUILD_MODE:-debug}"
BUNDLE_NAME="si.octoterm.app"
ABILITY_NAME="EntryAbility"

DO_INSTALL=1
DO_LAUNCH=0
SKIP_DOTNET=0

usage() {
  cat <<EOF
Usage: $(basename "$0") [options]

Options:
  --no-install    Build and assemble the HAP without running hdc install
  --launch        Launch ${BUNDLE_NAME}/${ABILITY_NAME} on the connected emulator after install
  --skip-dotnet   Skip dotnet publish (reuse existing publish output under packaging/ohos/build/publish)
  --release       Build HAP in release mode (default: debug)
  -h, --help      Show this help
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --no-install) DO_INSTALL=0 ;;
    --launch) DO_LAUNCH=1 ;;
    --skip-dotnet) SKIP_DOTNET=1 ;;
    --release) BUILD_MODE="release" ;;
    -h|--help) usage; exit 0 ;;
    *) echo "Unknown option: $1" >&2; usage; exit 2 ;;
  esac
  shift
done

BUILD_ROOT="${OHOS_DIR}/build"
PUBLISH_DIR="${BUILD_ROOT}/publish"
HAP_DIR="${BUILD_ROOT}/hap"
CACHE_DIR="${BUILD_ROOT}/cache"
APP_PROJ="${REPO_ROOT}/src/Octopus.Mobile.Ohos/Octopus.Mobile.Ohos.csproj"
READELF="${OHOS_NATIVE_ROOT}/llvm/bin/llvm-readelf"

if [[ ! -x "${READELF}" ]]; then
  echo "ERROR: llvm-readelf not found at ${READELF}" >&2
  exit 1
fi

mkdir -p "${BUILD_ROOT}" "${CACHE_DIR}/hvigor" "${CACHE_DIR}/ohpm"

if [[ "${SKIP_DOTNET}" -eq 0 ]]; then
  echo "==> [1/5] Cleaning Octopus.Mobile.Ohos bin/obj to avoid stale NativeAOT cache"
  rm -rf "${REPO_ROOT}/src/Octopus.Mobile.Ohos/bin" "${REPO_ROOT}/src/Octopus.Mobile.Ohos/obj" "${PUBLISH_DIR}"

  echo "==> [2/5] Publishing Octopus.Mobile.Ohos as NativeAOT ${RID} shared library"
  dotnet publish "${APP_PROJ}" \
    -c Release \
    -r "${RID}" \
    -o "${PUBLISH_DIR}" \
    -p:OpenHarmonyBuild=true \
    -p:OpenHarmonyApiLevel="${API_LEVEL}" \
    -p:OpenHarmonyAbi="${ABI}" \
    -p:OpenHarmonySdkRoot="${OHOS_SDK_ROOT}" \
    -p:OpenHarmonyNativeRoot="${OHOS_NATIVE_ROOT}" \
    -m:1 -nr:false
else
  echo "==> [1-2/5] Skipping dotnet publish (--skip-dotnet)"
fi

# Guard against the net11 liblib double-prefix pitfall (see PORTING-NOTES.md).
APP_SO="${PUBLISH_DIR}/libavalonia_ohos_app.so"
if [[ ! -f "${APP_SO}" && -f "${PUBLISH_DIR}/liblibavalonia_ohos_app.so" ]]; then
  cp "${PUBLISH_DIR}/liblibavalonia_ohos_app.so" "${APP_SO}"
fi
if [[ ! -f "${APP_SO}" ]]; then
  echo "ERROR: NativeAOT output ${APP_SO} not found in ${PUBLISH_DIR}" >&2
  ls -la "${PUBLISH_DIR}" >&2 || true
  exit 1
fi

echo "==> Verifying ELF architecture and avaoh_* exports in ${APP_SO}"
ELF_INFO="$("${READELF}" --file-header --dyn-syms --wide "${APP_SO}")"
if ! grep -q "Machine:.*AArch64" <<<"${ELF_INFO}"; then
  echo "ERROR: ${APP_SO} is not an AArch64 ELF binary" >&2
  exit 1
fi

REQUIRED_EXPORTS=(
  avaoh_resize avaoh_destroy avaoh_touch avaoh_touch_with_details
  avaoh_key avaoh_pointer avaoh_pointer_with_gesture avaoh_input_blur avaoh_paste avaoh_drag
  avaoh_set_lifecycle avaoh_set_theme avaoh_set_accent avaoh_set_displays avaoh_set_window_position
  avaoh_set_surface_offset avaoh_request_back
  avaoh_set_avoid_area avaoh_set_child_avoid_area avaoh_set_window_inset_properties avaoh_clear_window_insets
  avaoh_accessibility_configure avaoh_accessibility_invoke avaoh_accessibility_action
  avaoh_update_child_surface avaoh_close_child_surface avaoh_report_child_frame
  avaoh_report_child_event avaoh_request_child_close avaoh_report_tray_event
  avaoh_report_title_bar avaoh_title_bar_press
)
for sym in "${REQUIRED_EXPORTS[@]}"; do
  if ! grep -qw "${sym}" <<<"${ELF_INFO}"; then
    echo "ERROR: ${APP_SO} is missing exported symbol: ${sym}" >&2
    exit 1
  fi
done
echo "Verified $(stat -f '%z' "${APP_SO}") bytes, AArch64 ELF, all ${#REQUIRED_EXPORTS[@]} avaoh_* exports present."

echo "==> [3/5] Staging HAP project at ${HAP_DIR}"
rm -rf "${HAP_DIR}"
mkdir -p "${HAP_DIR}"
cp -R "${OHOS_DIR}/Hap-template/." "${HAP_DIR}/"
cp -R "${REPO_ROOT}/src/Avalonia.OpenHarmony/Avalonia.OpenHarmony.ArkTS/." "${HAP_DIR}/entry/src/main/"
mkdir -p "${HAP_DIR}/entry/src/main/cpp"
cp -R "${REPO_ROOT}/src/Avalonia.OpenHarmony/Avalonia.OpenHarmony.Native/." "${HAP_DIR}/entry/src/main/cpp/"

LIBS_DIR="${HAP_DIR}/entry/libs/${ABI}"
mkdir -p "${LIBS_DIR}"

# Patch and stage the 10 musl graphics libraries (never copy unpatched NuGet binaries from publish dir).
python3 "${SCRIPT_DIR}/prep_graphics.py" \
  --abi "${ABI}" \
  --dest "${LIBS_DIR}" \
  --nuget-root "${NUGET_ROOT}" \
  --prebuilt-root "${OHOS_DIR}/prebuilt" \
  --native-root "${OHOS_NATIVE_ROOT}"

cp "${APP_SO}" "${LIBS_DIR}/libavalonia_ohos_app.so"

# Stage ICU / OpenSSL runtime companion libs (musl-patched Alpine pair; see PORTING-NOTES.md).
for rt_lib in libicui18n.so.72 libicuuc.so.72 libcrypto.so.3 libssl.so.3; do
  if [[ -f "${OHOS_DIR}/runtime-native/${rt_lib}" ]]; then
    cp "${OHOS_DIR}/runtime-native/${rt_lib}" "${LIBS_DIR}/${rt_lib}"
  fi
done

# Stage the OHOS musl terminal emulation library (never the glibc NuGet copy from publish/).
if [[ -f "${OHOS_DIR}/ghostty/dist/libghostty-vt.so" ]]; then
  cp "${OHOS_DIR}/ghostty/dist/libghostty-vt.so" "${LIBS_DIR}/libghostty-vt.so"
fi

echo "==> [4/5] Building HAP via ohpm + hvigorw (buildMode=${BUILD_MODE})"
export DEVECO_SDK_HOME="${DEVECO_ROOT}/sdk"
export JAVA_HOME
export HVIGOR_USER_HOME="${CACHE_DIR}/hvigor"
export OHPM_HOME="${CACHE_DIR}/ohpm"
export PATH="${DEVECO_ROOT}/tools/node/bin:${DEVECO_ROOT}/tools/ohpm/bin:${DEVECO_ROOT}/tools/hvigor/bin:${JAVA_HOME}/bin:${PATH}"

(
  cd "${HAP_DIR}"
  ohpm install --all
  hvigorw assembleHap --mode module -p product=default -p module=entry@default -p "buildMode=${BUILD_MODE}" --no-daemon
)

UNSIGNED_HAP="${HAP_DIR}/entry/build/default/outputs/default/entry-default-unsigned.hap"
HAP_OUT="${UNSIGNED_HAP}"

# Sign with hap-sign-tool when local materials exist (~/.octopus/ohos-sign; passwords stay out of git).
# hvigor's own signingConfigs path expects IDE-encrypted passwords, so we sign post-build instead.
SIGN_DIR="${HOME}/.octopus/ohos-sign"
if [[ -f "${UNSIGNED_HAP}" && -f "${SIGN_DIR}/octopus-debug.p7b" ]]; then
  if [[ "${BUILD_MODE}" == "release" && -f "${SIGN_DIR}/octopus-release.p7b" ]]; then
    SIGN_CERT="${SIGN_DIR}/octopus-release.cer"
    SIGN_P7B="${SIGN_DIR}/octopus-release.p7b"
    SIGN_P12="${SIGN_DIR}/octopus-ohos-release.p12"
    SIGN_ALIAS="octopus-ohos-release"
    SIGN_PASS_FILE="${SIGN_DIR}/.storepass-release"
  else
    SIGN_CERT="${SIGN_DIR}/octopus-debug.cer"
    SIGN_P7B="${SIGN_DIR}/octopus-debug.p7b"
    SIGN_P12="${SIGN_DIR}/octopus-ohos.p12"
    SIGN_ALIAS="octopus-ohos"
    SIGN_PASS_FILE="${SIGN_DIR}/.storepass"
  fi
  if [[ -f "${SIGN_PASS_FILE}" && -f "${SIGN_CERT}" && -f "${SIGN_P12}" ]]; then
    SIGNED_HAP_PATH="${HAP_DIR}/entry/build/default/outputs/default/entry-default-signed.hap"
    echo "==> Signing HAP with hap-sign-tool (cert=${SIGN_CERT##*/}, alias=${SIGN_ALIAS})"
    "${JAVA_HOME}/bin/java" -jar "${OHOS_SDK_ROOT}/openharmony/toolchains/lib/hap-sign-tool.jar" sign-app \
      -mode localSign \
      -keyAlias "${SIGN_ALIAS}" \
      -keyPwd "$(cat "${SIGN_PASS_FILE}")" \
      -appCertFile "${SIGN_CERT}" \
      -profileFile "${SIGN_P7B}" \
      -inFile "${UNSIGNED_HAP}" \
      -signAlg SHA256withECDSA \
      -keystoreFile "${SIGN_P12}" \
      -keystorePwd "$(cat "${SIGN_PASS_FILE}")" \
      -outFile "${SIGNED_HAP_PATH}" \
      -compatibleVersion 26
    HAP_OUT="${SIGNED_HAP_PATH}"
  fi
fi
if [[ ! -f "${HAP_OUT}" ]]; then
  echo "ERROR: expected HAP not produced at ${HAP_OUT}" >&2
  exit 1
fi
echo "Built HAP: ${HAP_OUT} ($(stat -f '%z' "${HAP_OUT}") bytes)"

if [[ "${DO_INSTALL}" -eq 1 ]]; then
  echo "==> [5/5] Installing HAP on emulator via hdc"
  "${HDC}" install "${HAP_OUT}"
  if [[ "${DO_LAUNCH}" -eq 1 ]]; then
    echo "==> Launching ${BUNDLE_NAME}/${ABILITY_NAME}"
    "${HDC}" shell aa start -b "${BUNDLE_NAME}" -a "${ABILITY_NAME}"
  fi
else
  echo "==> [5/5] Skipping hdc install (--no-install)"
fi
