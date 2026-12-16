# Runs the automated Steam Frame Vulkan validation suite (spirv-val + Mesa Lavapipe +
# VK_LAYER_KHRONOS_validation) locally via Docker Desktop on Windows.
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot

docker run --rm `
  -v "${repo}:/repo:ro" `
  public.ecr.aws/ubuntu/ubuntu:24.04 `
  bash -c 'set -euo pipefail; export DEBIAN_FRONTEND=noninteractive; apt-get update -qq; apt-get install -y -qq --no-install-recommends g++ python3 libvulkan-dev mesa-vulkan-drivers vulkan-validationlayers spirv-tools >/dev/null; export REPO_ROOT=/repo; sed "s/\r$//" /repo/scripts/test-steam-frame-vulkan.sh | bash'
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
