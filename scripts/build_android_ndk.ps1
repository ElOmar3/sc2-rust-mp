<#
.SYNOPSIS
    Builds SC2-NetCore native Rust library (libsc_net_core.so) for Android arm64-v8a and armeabi-v7a.
.DESCRIPTION
    Portable Android NDK release builder (API level 24 by default).
    Detects Android NDK automatically via -NdkPath, ANDROID_NDK_HOME, ANDROID_NDK_ROOT,
    ANDROID_HOME/ndk, ANDROID_SDK_ROOT/ndk, LOCALAPPDATA\Android\Sdk\ndk, or Downloads\android-ndk-*.
#>
param(
    [string]$NdkPath = "",
    [int]$ApiLevel = 24,
    [switch]$SkipPack
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$rustCoreDir = Join-Path $repoRoot "rust_core"
$manifestPath = Join-Path $rustCoreDir "Cargo.toml"

function Resolve-AndroidNdkPath([string]$explicitPath) {
    $candidates = @()
    if ($explicitPath) { $candidates += $explicitPath }
    if ($env:ANDROID_NDK_HOME) { $candidates += $env:ANDROID_NDK_HOME }
    if ($env:ANDROID_NDK_ROOT) { $candidates += $env:ANDROID_NDK_ROOT }

    foreach ($sdkVar in @($env:ANDROID_HOME, $env:ANDROID_SDK_ROOT, (Join-Path $env:LOCALAPPDATA "Android\Sdk"))) {
        if ($sdkVar -and (Test-Path $sdkVar)) {
            $ndkContainer = Join-Path $sdkVar "ndk"
            if (Test-Path $ndkContainer) {
                $versions = Get-ChildItem -Path $ndkContainer -Directory -ErrorAction SilentlyContinue | Sort-Object Name -Descending
                foreach ($v in $versions) { $candidates += $v.FullName }
            }
            $ndkBundle = Join-Path $sdkVar "ndk-bundle"
            if (Test-Path $ndkBundle) { $candidates += $ndkBundle }
        }
    }

    $downloadsDir = Join-Path $env:USERPROFILE "Downloads"
    if (Test-Path $downloadsDir) {
        $dlNdks = Get-ChildItem -Path $downloadsDir -Directory -Filter "android-ndk-*" -ErrorAction SilentlyContinue | Sort-Object Name -Descending
        foreach ($d in $dlNdks) { $candidates += $d.FullName }
    }

    foreach ($c in $candidates) {
        if (-not $c) { continue }
        $llvmBin = Join-Path $c "toolchains\llvm\prebuilt\windows-x86_64\bin"
        if (Test-Path $llvmBin) {
            return $c
        }
    }
    return $null
}

$resolvedNdk = Resolve-AndroidNdkPath $NdkPath
if (-not $resolvedNdk) {
    Write-Error @"
Android NDK not found.
Install Android NDK r26d (or newer) via Android Studio SDK Manager or download from https://developer.android.com/ndk/downloads,
then set `$env:ANDROID_NDK_HOME` or pass `-NdkPath <path>`.
"@
    exit 1
}

$llvmBin = Join-Path $resolvedNdk "toolchains\llvm\prebuilt\windows-x86_64\bin"
$arm64Clang = Join-Path $llvmBin "aarch64-linux-android$ApiLevel-clang.cmd"
$armv7Clang = Join-Path $llvmBin "armv7a-linux-androideabi$ApiLevel-clang.cmd"
$llvmAr = Join-Path $llvmBin "llvm-ar.exe"

if (-not (Test-Path $arm64Clang) -or -not (Test-Path $armv7Clang)) {
    Write-Error "Expected NDK clang wrappers not found for API $ApiLevel in: $llvmBin"
    exit 1
}

Write-Host "============================================================"
Write-Host "  SC2-NetCore Android NDK Builder (API $ApiLevel)"
Write-Host "  NDK: $resolvedNdk"
Write-Host "============================================================"

# Ensure required Rust Android targets are installed
$installedTargets = (rustup target list --installed) -join "`n"
foreach ($target in @("aarch64-linux-android", "armv7-linux-androideabi")) {
    if ($installedTargets -notmatch [regex]::Escape($target)) {
        Write-Host "[*] Installing rustup target: $target"
        rustup target add $target
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
}

$env:ANDROID_NDK_HOME = $resolvedNdk
$env:CARGO_TARGET_AARCH64_LINUX_ANDROID_LINKER = $arm64Clang
$env:CARGO_TARGET_AARCH64_LINUX_ANDROID_AR = $llvmAr
$env:CARGO_TARGET_AARCH64_LINUX_ANDROID_RUSTFLAGS = "-C link-arg=-Wl,-z,max-page-size=16384"
$env:CC_aarch64_linux_android = $arm64Clang
$env:AR_aarch64_linux_android = $llvmAr

$env:CARGO_TARGET_ARMV7_LINUX_ANDROIDEABI_LINKER = $armv7Clang
$env:CARGO_TARGET_ARMV7_LINUX_ANDROIDEABI_AR = $llvmAr
$env:CC_armv7_linux_androideabi = $armv7Clang
$env:AR_armv7_linux_androideabi = $llvmAr

Write-Host "`n[*] Building arm64-v8a (aarch64-linux-android)..."
cargo build --release --lib --manifest-path $manifestPath --target aarch64-linux-android
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "`n[*] Building armeabi-v7a (armv7-linux-androideabi)..."
cargo build --release --lib --manifest-path $manifestPath --target armv7-linux-androideabi
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$arm64So = Join-Path $rustCoreDir "target\aarch64-linux-android\release\libsc_net_core.so"
$armv7So = Join-Path $rustCoreDir "target\armv7-linux-androideabi\release\libsc_net_core.so"

foreach ($item in @(@("arm64-v8a", $arm64So), @("armeabi-v7a", $armv7So))) {
    $abi = $item[0]
    $path = $item[1]
    if (-not (Test-Path $path)) {
        Write-Error "Missing expected output for ${abi}: $path"
        exit 1
    }
    $fi = Get-Item $path
    $hash = (Get-FileHash -Path $path -Algorithm SHA256).Hash
    Write-Host "[+] Built $abi : $($fi.Length) bytes | SHA256=$hash"
}

# Verify Android 15/16 16 KB page-size alignment on arm64-v8a PT_LOAD segments
$arm64Bytes = [System.IO.File]::ReadAllBytes($arm64So)
$ePhoff = [BitConverter]::ToUInt64($arm64Bytes, 32)
$ePhentsize = [BitConverter]::ToUInt16($arm64Bytes, 54)
$ePhnum = [BitConverter]::ToUInt16($arm64Bytes, 56)
for ($i = 0; $i -lt $ePhnum; $i++) {
    $off = [int]($ePhoff + $i * $ePhentsize)
    $pType = [BitConverter]::ToUInt32($arm64Bytes, $off)
    if ($pType -eq 1) {
        $pAlign = [BitConverter]::ToUInt64($arm64Bytes, $off + 48)
        if ($pAlign -lt 16384) {
            Write-Error "arm64-v8a PT_LOAD[$i] has p_align=$pAlign (< 16384). Android 15/16 16 KB page alignment failed!"
            exit 1
        }
    }
}
Write-Host "[+] Verified arm64-v8a ELF PT_LOAD alignment >= 16384 bytes (Android 15/16 16 KB page-size compatible)."

if (-not $SkipPack) {
    Write-Host "`n[*] Running pack_scmod to verify symbols and package SC2NetCore.scmod..."
    cargo run --release --manifest-path $manifestPath --bin pack_scmod
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Write-Host "`n[SUCCESS] Android NDK build complete."
