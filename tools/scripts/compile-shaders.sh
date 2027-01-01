#!/usr/bin/env bash
# Compiles the embedded GLSL shaders to SPIR-V and validates them for Vulkan 1.3. Mirrors tools/scripts/compile-shaders.ps1:
# keep the two shader lists identical (sources, defines, outputs and order).
# Uses glslc (shaderc, Vulkan SDK) when available, else glslangValidator. On macOS: brew install glslang spirv-tools
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
cd "$root"

if command -v glslc >/dev/null 2>&1; then
    compile() { glslc --target-env=vulkan1.3 "$@"; }
    compiler="glslc"
elif command -v glslangValidator >/dev/null 2>&1; then
    compile() {
        local defines=() output="" source=""
        while (($#)); do
            case "$1" in
                -O) defines+=("-Os"); shift ;;
                -D*) defines+=("$1"); shift ;;
                -o) output="$2"; shift 2 ;;
                *) source="$1"; shift ;;
            esac
        done
        glslangValidator --quiet -V --target-env vulkan1.3 ${defines[@]+"${defines[@]}"} -o "$output" "$source"
    }
    compiler="glslangValidator"
else
    echo "Neither glslc nor glslangValidator was found. Install the Vulkan SDK or: brew install glslang" >&2
    exit 1
fi

if ! command -v spirv-val >/dev/null 2>&1; then
    echo "spirv-val was not found. Install the Vulkan SDK or: brew install spirv-tools" >&2
    exit 1
fi
validate() {
    spirv-val --target-env vulkan1.3 "$1"
    echo "Validated $1"
}

echo "Shader compiler: $compiler"
shaders=(
    src/Smoke.Graphics.Vulkan/Shaders/viewport.vert
    src/Smoke.Graphics.Vulkan/Shaders/viewport.prelim.frag
    src/Smoke.Graphics.Vulkan/Shaders/viewport.depth.mask.frag
    src/Smoke.Graphics.Vulkan/Shaders/sky.vert
    src/Smoke.Graphics.Vulkan/Shaders/sky.frag
    src/Smoke.Graphics.Vulkan/Shaders/overlay.vert
    src/Smoke.Graphics.Vulkan/Shaders/overlay.frag
)
for source in "${shaders[@]}"; do
    compile "$source" -o "$source.spv"
    validate "$source.spv"
done

viewport_dir=src/Smoke.Graphics.Vulkan/Shaders
compile -O "$viewport_dir/viewport.frag" -o "$viewport_dir/viewport.frag.spv"
validate "$viewport_dir/viewport.frag.spv"
compile -O -DSMOKE_LEAN_OPAQUE=1 "$viewport_dir/viewport.frag" -o "$viewport_dir/viewport.simple.frag.spv"
validate "$viewport_dir/viewport.simple.frag.spv"
compile -DGPU_INSTANCING "$viewport_dir/viewport.vert" -o "$viewport_dir/viewport.instanced.vert.spv"
validate "$viewport_dir/viewport.instanced.vert.spv"
compile -DGPU_SKINNING "$viewport_dir/viewport.vert" -o "$viewport_dir/viewport.skinned.vert.spv"
validate "$viewport_dir/viewport.skinned.vert.spv"
compile -DSHADOW_PASS "$viewport_dir/viewport.vert" -o "$viewport_dir/viewport.shadow.vert.spv"
validate "$viewport_dir/viewport.shadow.vert.spv"
compile -DSHADOW_PASS -DGPU_INSTANCING "$viewport_dir/viewport.vert" -o "$viewport_dir/viewport.shadow.instanced.vert.spv"
validate "$viewport_dir/viewport.shadow.instanced.vert.spv"
compile -DSHADOW_PASS -DGPU_SKINNING "$viewport_dir/viewport.vert" -o "$viewport_dir/viewport.shadow.skinned.vert.spv"
validate "$viewport_dir/viewport.shadow.skinned.vert.spv"
compile -DSHADOW_PASS -DSHADOW_MASK "$viewport_dir/viewport.vert" -o "$viewport_dir/viewport.shadow.mask.vert.spv"
validate "$viewport_dir/viewport.shadow.mask.vert.spv"
compile -DSHADOW_PASS -DSHADOW_MASK -DGPU_INSTANCING "$viewport_dir/viewport.vert" -o "$viewport_dir/viewport.shadow.mask.instanced.vert.spv"
validate "$viewport_dir/viewport.shadow.mask.instanced.vert.spv"
compile -DSHADOW_PASS -DSHADOW_MASK -DGPU_SKINNING "$viewport_dir/viewport.vert" -o "$viewport_dir/viewport.shadow.mask.skinned.vert.spv"
validate "$viewport_dir/viewport.shadow.mask.skinned.vert.spv"
compile "$viewport_dir/viewport.shadow.mask.frag" -o "$viewport_dir/viewport.shadow.mask.frag.spv"
validate "$viewport_dir/viewport.shadow.mask.frag.spv"
compile "$viewport_dir/fullscreen.vert" -o "$viewport_dir/fullscreen.vert.spv"
validate "$viewport_dir/fullscreen.vert.spv"
compile "$viewport_dir/fsr_easu.comp" -o "$viewport_dir/fsr_easu.comp.spv"
validate "$viewport_dir/fsr_easu.comp.spv"
compile "$viewport_dir/post.frag" -o "$viewport_dir/post.frag.spv"
validate "$viewport_dir/post.frag.spv"
compile "$viewport_dir/ssao.comp" -o "$viewport_dir/ssao.comp.spv"
validate "$viewport_dir/ssao.comp.spv"
compile "$viewport_dir/clouds_depth.comp" -o "$viewport_dir/clouds_depth.comp.spv"
validate "$viewport_dir/clouds_depth.comp.spv"
compile "$viewport_dir/clouds_march.comp" -o "$viewport_dir/clouds_march.comp.spv"
validate "$viewport_dir/clouds_march.comp.spv"
compile -DCLOUD_SHADOW "$viewport_dir/clouds_march.comp" -o "$viewport_dir/clouds_shadow.comp.spv"
validate "$viewport_dir/clouds_shadow.comp.spv"
compile "$viewport_dir/clouds_composite.frag" -o "$viewport_dir/clouds_composite.frag.spv"
validate "$viewport_dir/clouds_composite.frag.spv"
compile "$viewport_dir/fog_inject.comp" -o "$viewport_dir/fog_inject.comp.spv"
validate "$viewport_dir/fog_inject.comp.spv"
compile "$viewport_dir/fog_integrate.comp" -o "$viewport_dir/fog_integrate.comp.spv"
validate "$viewport_dir/fog_integrate.comp.spv"
compile "$viewport_dir/fog_composite.frag" -o "$viewport_dir/fog_composite.frag.spv"
validate "$viewport_dir/fog_composite.frag.spv"
compile "$viewport_dir/bloom_downsample.comp" -o "$viewport_dir/bloom_downsample.comp.spv"
validate "$viewport_dir/bloom_downsample.comp.spv"
compile "$viewport_dir/bloom_upsample.comp" -o "$viewport_dir/bloom_upsample.comp.spv"
validate "$viewport_dir/bloom_upsample.comp.spv"
compile "$viewport_dir/taa.comp" -o "$viewport_dir/taa.comp.spv"
validate "$viewport_dir/taa.comp.spv"
if [[ -d tools/Aot/Smoke.Graphics.Aot.cs ]]; then
    compile -DMOTION_READBACK "$viewport_dir/taa.comp" -o tools/Smoke.Graphics.Aot/taa.motion.comp.spv
    validate tools/Smoke.Graphics.Aot/taa.motion.comp.spv
fi
compile "$viewport_dir/motion_blur.comp" -o "$viewport_dir/motion_blur.comp.spv"
validate "$viewport_dir/motion_blur.comp.spv"
compile "$viewport_dir/dof.comp" -o "$viewport_dir/dof.comp.spv"
validate "$viewport_dir/dof.comp.spv"
compile "$viewport_dir/lake_water.frag" -o "$viewport_dir/lake_water.frag.spv"
validate "$viewport_dir/lake_water.frag.spv"
compile "$viewport_dir/hiz_downsample.comp" -o "$viewport_dir/hiz_downsample.comp.spv"
validate "$viewport_dir/hiz_downsample.comp.spv"
compile "$viewport_dir/gpu_cull.comp" -o "$viewport_dir/gpu_cull.comp.spv"
validate "$viewport_dir/gpu_cull.comp.spv"

compile "$viewport_dir/grass_field.comp" -o "$viewport_dir/grass_field.comp.spv"
validate "$viewport_dir/grass_field.comp.spv"

compile "$viewport_dir/grass_field.vert" -o "$viewport_dir/grass_field.vert.spv"
validate "$viewport_dir/grass_field.vert.spv"

compile "$viewport_dir/grass_field.vert" -DSHADOW_PASS -o "$viewport_dir/grass_field.shadow.vert.spv"
validate "$viewport_dir/grass_field.shadow.vert.spv"

compile "$viewport_dir/grass_field.frag" -o "$viewport_dir/grass_field.frag.spv"
validate "$viewport_dir/grass_field.frag.spv"
compile "$viewport_dir/exposure_histogram.comp" -o "$viewport_dir/exposure_histogram.comp.spv"
validate "$viewport_dir/exposure_histogram.comp.spv"
compile "$viewport_dir/exposure_adapt.comp" -o "$viewport_dir/exposure_adapt.comp.spv"
validate "$viewport_dir/exposure_adapt.comp.spv"
compile "$viewport_dir/msdf_ui.vert" -o "$viewport_dir/msdf_ui.vert.spv"
validate "$viewport_dir/msdf_ui.vert.spv"
compile "$viewport_dir/msdf_ui.frag" -o "$viewport_dir/msdf_ui.frag.spv"
validate "$viewport_dir/msdf_ui.frag.spv"
compile "$viewport_dir/debug_line.vert" -o "$viewport_dir/debug_line.vert.spv"
validate "$viewport_dir/debug_line.vert.spv"
compile "$viewport_dir/debug_line.frag" -o "$viewport_dir/debug_line.frag.spv"
validate "$viewport_dir/debug_line.frag.spv"
compile "$viewport_dir/gpu_particles.comp" -o "$viewport_dir/gpu_particles.comp.spv"
validate "$viewport_dir/gpu_particles.comp.spv"
compile "$viewport_dir/gpu_particles.vert" -o "$viewport_dir/gpu_particles.vert.spv"
validate "$viewport_dir/gpu_particles.vert.spv"
compile "$viewport_dir/gpu_particles.frag" -o "$viewport_dir/gpu_particles.frag.spv"
validate "$viewport_dir/gpu_particles.frag.spv"

dotnet run --project tools/Shaders/Smoke.ShaderTool -c Release -- stamp-shaders "$PWD"
