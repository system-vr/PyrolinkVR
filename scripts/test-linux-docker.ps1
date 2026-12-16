# Runs the automated Linux driver, PipeWire/Portal ScreenCast, and .NET tests inside Docker from Windows,
# without needing a separate Linux machine for routine regression checks.
param(
    [switch]$SkipAbiBuild,
    [switch]$SkipUnitTests
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot\..").Path
$repoUnix = $repo -replace '\\', '/'

function Invoke-DockerBash([string]$Image, [string]$Script) {
    $lfBytes = [System.Text.Encoding]::UTF8.GetBytes(($Script -replace "`r`n", "`n"))
    $b64 = [Convert]::ToBase64String($lfBytes)
    & docker run --rm -v "${repoUnix}:/work" -w /work $Image bash -lc "echo $b64 | base64 -d | bash"
    if ($LASTEXITCODE -ne 0) {
        throw "Docker command in $Image failed with exit code $LASTEXITCODE"
    }
}

try {
    if (-not $SkipAbiBuild) {
        Write-Host "== Building Linux driver & OpenXR layer in public.ecr.aws/ubuntu/ubuntu:20.04 (glibc 2.31 ABI) ==" -ForegroundColor Cyan
        Invoke-DockerBash 'public.ecr.aws/ubuntu/ubuntu:20.04' @'
set -euo pipefail
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y -qq g++ cmake make pkg-config curl binutils >/dev/null
bash scripts/build-driver.sh
for so in streamer/vrbridge/pkg/pyrolinkvr/bin/linux64/driver_pyrolinkvr.so streamer/vrbridge/pkg/pyrolinkvr/bin/linux64/libpyrolinkvr_openxr_layer.so; do
    if objdump -T "$so" | grep -q 'GLIBCXX_'; then
        echo "ERROR: $so depends on libstdc++ GLIBCXX_ symbols" >&2
        exit 1
    fi
done
'@
    }

    Write-Host "== Running Linux codec build + automated VR driver & PipeWire portal harnesses in sdk:10.0 ==" -ForegroundColor Cyan
    $unitCmd = if ($SkipUnitTests) { '' } else {
        @'
dotnet build PyrolinkVR.Linux.slnf --no-restore -p:WarningsAsErrors=CA1416
dotnet test PyrolinkVR.Linux.slnf --no-build \
  --filter "FullyQualifiedName!~ProtocolConformanceTests&FullyQualifiedName!~ParsesBytesFromTheHeadsetClientEncoder&FullyQualifiedName!~ParsesControllerPosesAndButtonsFromTheClientEncoder&FullyQualifiedName!~KeepsGripAndAimSeparatelyAndLatestWins&FullyQualifiedName!~GpuEncodeTests&FullyQualifiedName!~CodecInteropTests&FullyQualifiedName!~BenchmarkTests&FullyQualifiedName!~StereoEncodePipelineTests&FullyQualifiedName!~NativePipelineTests&FullyQualifiedName!~CroppedEncodeTests&FullyQualifiedName!~ScaledEncodeTests&FullyQualifiedName!~EncodeLoopbackTests"
'@
    }

    $sdkScript = @"
set -euo pipefail
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y -qq cmake ninja-build g++ gcc pkg-config libx11-dev libxext-dev libvulkan1 libvulkan-dev mesa-vulkan-drivers vulkan-validationlayers spirv-tools dbus pipewire wireplumber libpipewire-0.3-dev python3-dbus python3-gi >/dev/null
bash scripts/build-codec.sh
dotnet restore PyrolinkVR.Linux.slnf --force
$unitCmd
bash scripts/test-linux-driver.sh
bash scripts/test-linux-portal.sh
bash scripts/test-steam-frame-vulkan.sh
"@
    Invoke-DockerBash 'mcr.microsoft.com/dotnet/sdk:10.0' $sdkScript
}
finally {
    Write-Host "== Restoring Windows NuGet packages so local builds stay clean ==" -ForegroundColor DarkGray
    & dotnet restore "$repo\PyrolinkVR.sln" --force | Out-Null
}
