#!/usr/bin/env bash
# Build (and optionally install/run) a Deep OBD development APK on macOS/Linux.
#
# The dev build uses the package name de.holeschak.bmw_deep_obd.dev, so it is
# installed side by side with the Play Store app and does not touch its data.
#
# Usage: ./build-dev.sh [options]
#   -i, --install       install the APK on the connected Android device
#   -r, --run           install and start the app
#   -s, --serial ID     adb device serial (default: $ANDROID_SERIAL or first device)
#   -c, --clean         remove bin/ and obj/ before building
#       --pull-ecu      copy the ECU asset files (Ecu*.bin) from the Play Store app
#                       installed on the device into Assets/ (needed once)
#       --release       build Release instead of Debug
#   -h, --help          show this help

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJECT_DIR="$SCRIPT_DIR"
PROJECT_FILE="$PROJECT_DIR/BmwDeepObd.csproj"
LOCAL_PROPS="$PROJECT_DIR/BmwDeepObd.local.props"
TARGET_FRAMEWORK="net11.0-android37.2"
ANDROID_API="37.2"
APP_ID="de.holeschak.bmw_deep_obd.dev"
STORE_APP_ID="de.holeschak.bmw_deep_obd"
MAIN_ACTIVITY="de.holeschak.bmw_deep_obd.ActivityMain"
MIN_FREE_GB=3

CONFIGURATION="Debug"
DO_INSTALL=0
DO_RUN=0
DO_CLEAN=0
DO_PULL_ECU=0
SERIAL="${ANDROID_SERIAL:-}"

info()  { printf '\033[1;34m==>\033[0m %s\n' "$*"; }
warn()  { printf '\033[1;33mWarning:\033[0m %s\n' "$*" >&2; }
fail()  { printf '\033[1;31mError:\033[0m %s\n' "$*" >&2; exit 1; }

usage() {
    sed -n '2,16p' "$0" | sed 's/^# \{0,1\}//'
    exit 0
}

while [ $# -gt 0 ]; do
    case "$1" in
        -i|--install) DO_INSTALL=1 ;;
        -r|--run) DO_INSTALL=1; DO_RUN=1 ;;
        -s|--serial) shift; [ $# -gt 0 ] || fail "--serial needs a value"; SERIAL="$1" ;;
        -c|--clean) DO_CLEAN=1 ;;
        --pull-ecu) DO_PULL_ECU=1 ;;
        --release) CONFIGURATION="Release" ;;
        -h|--help) usage ;;
        *) fail "Unknown option: $1 (see --help)" ;;
    esac
    shift
done

# ---------------------------------------------------------------- tools
if [ -x "$HOME/.dotnet/dotnet" ]; then
    export DOTNET_ROOT="$HOME/.dotnet"
    export PATH="$DOTNET_ROOT:$PATH"
fi
command -v dotnet >/dev/null 2>&1 || fail "dotnet not found. Install the .NET 11 SDK:
  curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 11.0 --install-dir ~/.dotnet
  ~/.dotnet/dotnet workload install android"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
# referenced libraries also target Windows, allow restoring them on macOS/Linux
export EnableWindowsTargeting=true

dotnet workload list 2>/dev/null | grep -q '^android ' || fail "The .NET android workload is missing: dotnet workload install android"

ANDROID_SDK="${ANDROID_HOME:-${ANDROID_SDK_ROOT:-$HOME/Library/Android/sdk}}"
[ -d "$ANDROID_SDK" ] || fail "Android SDK not found at $ANDROID_SDK (set ANDROID_HOME)"
if [ ! -f "$ANDROID_SDK/platforms/android-$ANDROID_API/android.jar" ]; then
    fail "Android SDK platform $ANDROID_API is missing. Install it with:
  $ANDROID_SDK/cmdline-tools/latest/bin/sdkmanager \"platforms;android-$ANDROID_API\""
fi

ADB="adb"
if ! command -v adb >/dev/null 2>&1; then
    ADB="$ANDROID_SDK/platform-tools/adb"
fi

adb_cmd() {
    if [ -n "$SERIAL" ]; then
        "$ADB" -s "$SERIAL" "$@"
    else
        "$ADB" "$@"
    fi
}

select_device() {
    [ -x "$(command -v "$ADB")" ] || fail "adb not found"
    if [ -z "$SERIAL" ]; then
        SERIAL="$("$ADB" devices | awk 'NR>1 && $2=="device" {print $1; exit}')"
        [ -n "$SERIAL" ] || fail "No Android device connected (adb devices is empty)"
    fi
    "$ADB" -s "$SERIAL" get-state >/dev/null 2>&1 || fail "Device $SERIAL is not available"
    info "Using device $SERIAL ($("$ADB" -s "$SERIAL" shell getprop ro.product.model | tr -d '\r'))"
}

# ---------------------------------------------------------------- local build settings
if [ ! -f "$LOCAL_PROPS" ]; then
    info "Creating $(basename "$LOCAL_PROPS") (gitignored local build overrides)"
    cat > "$LOCAL_PROPS" <<'EOF'
<Project>
  <!-- Local macOS build overrides (gitignored) -->
  <Target Name="PostBuild" AfterTargets="PostBuildEvent">
    <Copy SourceFiles="$(ProjectDir)Xml/BmwDeepObd.xsd" DestinationFolder="$(ProjectDir)Xml/E61R/" />
  </Target>

  <!-- Dev build side by side with the Play Store app: dotnet build -p:DevBuild=true -->
  <PropertyGroup Condition="'$(DevBuild)' == 'true'">
    <ApplicationId>de.holeschak.bmw_deep_obd.dev</ApplicationId>
    <_DevManifest>obj/AndroidManifest.dev.xml</_DevManifest>
    <AndroidManifest>$(_DevManifest)</AndroidManifest>
    <RuntimeIdentifiers>android-arm64</RuntimeIdentifiers>
  </PropertyGroup>
  <Target Name="GenerateDevManifest" BeforeTargets="_GetAndroidPackageName;PrepareForBuild;_ValidateAndroidPackageProperties" Condition="'$(DevBuild)' == 'true'">
    <MakeDir Directories="$(MSBuildProjectDirectory)/obj" />
    <Exec Command="sed -e 's/package=&quot;de.holeschak.bmw_deep_obd&quot;/package=&quot;de.holeschak.bmw_deep_obd.dev&quot;/' &quot;$(MSBuildProjectDirectory)/AndroidManifest.xml&quot; &gt; &quot;$(MSBuildProjectDirectory)/$(_DevManifest)&quot;" />
  </Target>
  <!-- APK has no asset packs: put ECU files into the base APK (uncompressed for direct asset access) -->
  <PropertyGroup Condition="'$(DevBuild)' == 'true'">
    <AndroidStoreUncompressedFileExtensions>$(AndroidStoreUncompressedFileExtensions);.bin;.zip;.dex</AndroidStoreUncompressedFileExtensions>
  </PropertyGroup>
  <ItemGroup Condition="'$(DevBuild)' == 'true'">
    <AndroidAsset Update="Assets\Ecu*.bin;Assets\Sample*.zip;Assets\CaCerts*.zip" AssetPack="" DeliveryType="" />
  </ItemGroup>
</Project>
EOF
fi

# ---------------------------------------------------------------- adapter firmware placeholders
# The CAN adapter firmware (.hex) is built separately with MPLAB and is not in git.
# Empty placeholders allow compiling, but firmware update is not possible with this build.
missing_hex=0
while IFS= read -r hex; do
    hex_path="$PROJECT_DIR/$hex"
    if [ ! -e "$hex_path" ]; then
        mkdir -p "$(dirname "$hex_path")"
        : > "$hex_path"
        missing_hex=$((missing_hex + 1))
    fi
done < <(grep -o 'Include="\.\.[^"]*\.hex"' "$PROJECT_FILE" | sed -e 's/^Include="//' -e 's/"$//' -e 's#\\#/#g')
if [ "$missing_hex" -gt 0 ]; then
    warn "Created $missing_hex empty adapter firmware placeholder(s): adapter firmware update will not work in this build"
fi

# ---------------------------------------------------------------- ECU asset files
if [ "$DO_PULL_ECU" -eq 1 ]; then
    select_device
    store_split="$(adb_cmd shell pm path "$STORE_APP_ID" | tr -d '\r' | grep 'split_assets1' | sed 's/^package://' || true)"
    [ -n "$store_split" ] || fail "Play Store app $STORE_APP_ID with asset pack not found on the device"
    tmp_dir="$(mktemp -d)"
    trap 'rm -rf "$tmp_dir"' EXIT
    info "Pulling ECU asset pack from the device (about 600 MB, this takes a few minutes)"
    adb_cmd pull "$store_split" "$tmp_dir/split_assets1.apk"
    rm -f "$PROJECT_DIR"/Assets/Ecu*.bin
    unzip -o -j "$tmp_dir/split_assets1.apk" 'assets/Ecu*.bin' -d "$PROJECT_DIR/Assets/" >/dev/null
    rm -rf "$tmp_dir"
    trap - EXIT
    info "ECU files copied to Assets/"
fi

if ! ls "$PROJECT_DIR"/Assets/Ecu*.bin >/dev/null 2>&1; then
    warn "No ECU files (Assets/Ecu*.bin): the app will stop at startup with 'Unable to read the asset file'.
         Run once with --pull-ecu to copy them from the Play Store app on the device."
fi

# ---------------------------------------------------------------- disk space
free_kb="$(df -k "$PROJECT_DIR" | awk 'NR==2 {print $4}')"
if [ -n "$free_kb" ] && [ "$free_kb" -lt $((MIN_FREE_GB * 1024 * 1024)) ]; then
    warn "Only $((free_kb / 1024)) MB free disk space, the build needs about ${MIN_FREE_GB} GB"
fi

# ---------------------------------------------------------------- build
if [ "$DO_CLEAN" -eq 1 ]; then
    info "Cleaning bin/ and obj/"
    rm -rf "$PROJECT_DIR/bin" "$PROJECT_DIR/obj"
fi

LOG_FILE="$PROJECT_DIR/obj/build-dev.log"
mkdir -p "$PROJECT_DIR/obj"
info "Building $CONFIGURATION APK ($APP_ID), log: obj/build-dev.log"
start_time=$(date +%s)
# ReadyToRun needs a runtime pack that a plain restore does not fetch
# (NETSDK1094), so the dev Release build skips it.
EXTRA_PROPS=()
if [ "$CONFIGURATION" = "Release" ]; then
    EXTRA_PROPS+=(-p:PublishReadyToRun=false)
fi
if ! dotnet build "$PROJECT_FILE" \
        -c "$CONFIGURATION" \
        -f "$TARGET_FRAMEWORK" \
        -p:DevBuild=true \
        -p:AndroidPackageFormat=apk \
        -p:EmbedAssembliesIntoApk=true \
        -p:AndroidKeyStore=false \
        -p:AndroidSdkDirectory="$ANDROID_SDK" \
        ${EXTRA_PROPS[@]+"${EXTRA_PROPS[@]}"} \
        > "$LOG_FILE" 2>&1; then
    grep -E ' error ' "$LOG_FILE" | sort -u | head -20 >&2 || true
    fail "Build failed, see $LOG_FILE"
fi

APK="$PROJECT_DIR/bin/$CONFIGURATION/$TARGET_FRAMEWORK/$APP_ID-Signed.apk"
[ -f "$APK" ] || fail "APK not found: $APK"
apk_size="$(du -h "$APK" | cut -f1)"
info "Build succeeded in $(( $(date +%s) - start_time ))s: ${APK#"$PROJECT_DIR"/} ($apk_size)"

# ---------------------------------------------------------------- install / run
if [ "$DO_INSTALL" -eq 1 ]; then
    select_device
    info "Installing $APP_ID"
    adb_cmd install -r "$APK" | tail -1
    # adb installs are not dex-optimized ("run-from-apk"): every start would extract
    # classes.dex from the large APK on the main thread and the app is killed with
    # an ANR ("failed to complete startup"). Compile it once after the install.
    info "Optimizing app on device (dexopt)"
    adb_cmd shell cmd package compile -m speed-profile -f "$APP_ID" | tr -d '\r'
fi

if [ "$DO_RUN" -eq 1 ]; then
    info "Starting app"
    adb_cmd shell am force-stop "$APP_ID"
    sleep 1
    adb_cmd shell am start -n "$APP_ID/$MAIN_ACTIVITY" >/dev/null
fi
