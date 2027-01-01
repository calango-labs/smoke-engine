# Compiles the embedded GLSL shaders to SPIR-V and validates them for Vulkan 1.3. Mirrors tools/scripts/compile-shaders.sh:
# keep the two shader lists identical (sources, defines, outputs and order).
# Uses glslc (shaderc) from the LunarG Vulkan SDK ($env:VULKAN_SDK or C:\VulkanSDK) or from PATH, else glslangValidator
# from PATH. spirv-val comes from the same SDK or from PATH. Runs under Windows PowerShell 5.1 and PowerShell 7 (pwsh).
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent (Split-Path $PSScriptRoot)

function Find-Tool([string]$name) {
    $roots = @()
    if ($env:VULKAN_SDK) { $roots += $env:VULKAN_SDK }
    if ($env:OS -eq 'Windows_NT' -and (Test-Path -LiteralPath 'C:\VulkanSDK' -PathType Container)) {
        $roots += Get-ChildItem -LiteralPath 'C:\VulkanSDK' -Directory |
            Sort-Object { try { [version]$_.Name } catch { [version]'0.0' } } -Descending |
            Select-Object -ExpandProperty FullName
    }
    foreach ($root in $roots) {
        foreach ($candidate in "Bin/$name.exe", "bin/$name") {
            $path = Join-Path $root $candidate
            if (Test-Path -LiteralPath $path -PathType Leaf) { return $path }
        }
    }
    $command = Get-Command $name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { return $command.Source }
    return $null
}

$glslc = Find-Tool 'glslc'
$glslangValidator = if ($glslc) { $null } else { Find-Tool 'glslangValidator' }
if (-not $glslc -and -not $glslangValidator) {
    throw 'Neither glslc nor glslangValidator was found. Install the Vulkan SDK from https://vulkan.lunarg.com/sdk/home.'
}
$spirvValidator = Find-Tool 'spirv-val'
if (-not $spirvValidator) {
    throw 'spirv-val was not found. Install the Vulkan SDK (or SPIRV-Tools) to validate the compiled shaders.'
}

function Invoke-ShaderCompiler([string]$source, [string]$output, [string[]]$defines) {
    if ($glslc) {
        & $glslc --target-env=vulkan1.3 @defines $source -o $output
    }
    else {
        $defines = $defines -replace "^-O$", "-Os"
        & $glslangValidator --quiet -V --target-env vulkan1.3 @defines -o $output $source
    }
    if ($LASTEXITCODE -ne 0) { throw "GLSL compilation failed: $output" }
}

$viewport = 'src/Smoke.Graphics.Vulkan/Shaders'
# Source, output, defines. Same list and order as tools/scripts/compile-shaders.sh.
$shaders = @(
    @("$viewport/viewport.vert", "$viewport/viewport.vert.spv", @()),
    @("$viewport/viewport.frag", "$viewport/viewport.frag.spv", @("-O")),
    @("$viewport/viewport.frag", "$viewport/viewport.simple.frag.spv", @("-O", "-DSMOKE_LEAN_OPAQUE=1")),
    @("$viewport/viewport.prelim.frag", "$viewport/viewport.prelim.frag.spv", @()),
    @("$viewport/viewport.depth.mask.frag", "$viewport/viewport.depth.mask.frag.spv", @()),
    @("$viewport/sky.vert", "$viewport/sky.vert.spv", @()),
    @("$viewport/sky.frag", "$viewport/sky.frag.spv", @()),
    @("$viewport/overlay.vert", "$viewport/overlay.vert.spv", @()),
    @("$viewport/overlay.frag", "$viewport/overlay.frag.spv", @()),
    @("$viewport/viewport.vert", "$viewport/viewport.instanced.vert.spv", @('-DGPU_INSTANCING')),
    @("$viewport/viewport.vert", "$viewport/viewport.skinned.vert.spv", @('-DGPU_SKINNING')),
    @("$viewport/viewport.vert", "$viewport/viewport.shadow.vert.spv", @('-DSHADOW_PASS')),
    @("$viewport/viewport.vert", "$viewport/viewport.shadow.instanced.vert.spv", @('-DSHADOW_PASS', '-DGPU_INSTANCING')),
    @("$viewport/viewport.vert", "$viewport/viewport.shadow.skinned.vert.spv", @('-DSHADOW_PASS', '-DGPU_SKINNING')),
    @("$viewport/viewport.vert", "$viewport/viewport.shadow.mask.vert.spv", @('-DSHADOW_PASS', '-DSHADOW_MASK')),
    @("$viewport/viewport.vert", "$viewport/viewport.shadow.mask.instanced.vert.spv", @('-DSHADOW_PASS', '-DSHADOW_MASK', '-DGPU_INSTANCING')),
    @("$viewport/viewport.vert", "$viewport/viewport.shadow.mask.skinned.vert.spv", @('-DSHADOW_PASS', '-DSHADOW_MASK', '-DGPU_SKINNING')),
    @("$viewport/viewport.shadow.mask.frag", "$viewport/viewport.shadow.mask.frag.spv", @()),
    @("$viewport/fullscreen.vert", "$viewport/fullscreen.vert.spv", @()),
    @("$viewport/fsr_easu.comp", "$viewport/fsr_easu.comp.spv", @()),
    @("$viewport/post.frag", "$viewport/post.frag.spv", @()),
    @("$viewport/ssao.comp", "$viewport/ssao.comp.spv", @()),
    @("$viewport/clouds_depth.comp", "$viewport/clouds_depth.comp.spv", @()),
    @("$viewport/clouds_march.comp", "$viewport/clouds_march.comp.spv", @()),
    @("$viewport/clouds_march.comp", "$viewport/clouds_shadow.comp.spv", @('-DCLOUD_SHADOW')),
    @("$viewport/clouds_composite.frag", "$viewport/clouds_composite.frag.spv", @()),
    @("$viewport/fog_inject.comp", "$viewport/fog_inject.comp.spv", @()),
    @("$viewport/fog_integrate.comp", "$viewport/fog_integrate.comp.spv", @()),
    @("$viewport/fog_composite.frag", "$viewport/fog_composite.frag.spv", @()),
    @("$viewport/bloom_downsample.comp", "$viewport/bloom_downsample.comp.spv", @()),
    @("$viewport/bloom_upsample.comp", "$viewport/bloom_upsample.comp.spv", @()),
    @("$viewport/taa.comp", "$viewport/taa.comp.spv", @()),
    @("$viewport/taa.comp", "tools/Smoke.Graphics.Aot/taa.motion.comp.spv", @('-DMOTION_READBACK')),
    @("$viewport/motion_blur.comp", "$viewport/motion_blur.comp.spv", @()),
    @("$viewport/dof.comp", "$viewport/dof.comp.spv", @()),
    @("$viewport/lake_water.frag", "$viewport/lake_water.frag.spv", @()),
    @("$viewport/hiz_downsample.comp", "$viewport/hiz_downsample.comp.spv", @()),
    @("$viewport/gpu_cull.comp", "$viewport/gpu_cull.comp.spv", @()),
    @("$viewport/grass_field.comp", "$viewport/grass_field.comp.spv", @()),
    @("$viewport/grass_field.vert", "$viewport/grass_field.vert.spv", @()),
    @("$viewport/grass_field.vert", "$viewport/grass_field.shadow.vert.spv", @('-DSHADOW_PASS')),
    @("$viewport/grass_field.frag", "$viewport/grass_field.frag.spv", @()),
    @("$viewport/exposure_histogram.comp", "$viewport/exposure_histogram.comp.spv", @()),
    @("$viewport/exposure_adapt.comp", "$viewport/exposure_adapt.comp.spv", @()),
    @("$viewport/msdf_ui.vert", "$viewport/msdf_ui.vert.spv", @()),
    @("$viewport/msdf_ui.frag", "$viewport/msdf_ui.frag.spv", @()),
    @("$viewport/debug_line.vert", "$viewport/debug_line.vert.spv", @()),
    @("$viewport/debug_line.frag", "$viewport/debug_line.frag.spv", @()),
    @("$viewport/gpu_particles.comp", "$viewport/gpu_particles.comp.spv", @()),
    @("$viewport/gpu_particles.vert", "$viewport/gpu_particles.vert.spv", @()),
    @("$viewport/gpu_particles.frag", "$viewport/gpu_particles.frag.spv", @())
)

Push-Location $repoRoot
try {
    Write-Host "Shader compiler: $(if ($glslc) { 'glslc' } else { 'glslangValidator' })"
    foreach ($shader in $shaders) {
        $source, $output, $defines = $shader
        if ($output -eq 'tools/Smoke.Graphics.Aot/taa.motion.comp.spv' -and !(Test-Path 'tools/Smoke.Graphics.Aot')) { continue }
        Invoke-ShaderCompiler $source $output $defines
        & $spirvValidator --target-env vulkan1.3 $output
        if ($LASTEXITCODE -ne 0) { throw "SPIR-V validation failed: $output" }
        Write-Host "Validated $output"
    }
    dotnet run --project tools/Shaders/Smoke.ShaderTool -c Release -- stamp-shaders $repoRoot
    if ($LASTEXITCODE -ne 0) { throw 'Failed to update shader fingerprints.' }
}
finally { Pop-Location }
