# Volumetric clouds

Generate a field once on the loading thread. The renderer uploads it on first use. A game can also precompute a field with `VolumetricCloudNoiseFile.Encode` and load the resulting `.smcloud` file.

```csharp
using Smoke;
using Smoke.Graphics.Abstractions;
using Smoke.World;

sealed class CloudDemo : Game
{
    private VolumetricCloudNoise _field = null!;

    protected override ValueTask LoadAsync(CancellationToken cancellationToken)
    {
        _field = CloudField.Generate(seed: 17, peak: 0.35f, cancellationToken: cancellationToken);
        return ValueTask.CompletedTask;
    }

    protected override void ConfigureRenderer(IViewportRenderer renderer)
    {
        if (renderer is not IVolumetricCloudRenderer sky) return;
        sky.SetVolumetricCloudNoise(_field);
        sky.VolumetricClouds = new VolumetricCloudSettings().WithQuality(VolumetricCloudQuality.Light);
    }
}
```

For weather-driven games, pass the prepared field to `VolumetricCloudSubsystem` together with a sky profile. Let the subsystem own the upload. Each renderer accepts a single field. Use the same seed and peak to repeat a field on the same runtime. Bake a pack when identical bytes across runtime versions matter.

## Model

The generator builds periodic gradient noise using wrapped lattice indices, then blends it with distance to the nearest randomized cell point. A two-dimensional map controls humidity. Three volumes represent bulk density, folds and fine erosion. The curl of a scalar potential displaces the folds. The altitude profile peaks at a fraction of the distance from floor to ceiling. A separate jitter texture varies the sampling positions. These seven textures contain 250,880 bytes before GPU alignment and compression.

The wind controller wraps each displacement independently. Its vector overload accepts velocities in metres per second. Only the horizontal components affect the weather map. The three volumes can move vertically too.

The compute pass clips the ray to the layer and the opaque scene. Empty intervals increase the next step size. When a long step finds cloud, the renderer samples again at shorter spacing to avoid treating the entire interval as dense. Each occupied segment integrates Beer–Lambert attenuation with extinction in inverse kilometres. The lighting estimate uses a Henyey–Greenstein phase function and two weaker scattering terms. The first sunlight sample resolves nearby folds for self-shadowing. The final interval grows continuously as the light sampling budget increases, so the other samples move smoothly across budget boundaries. Wider view steps soften the finest erosion detail to limit aliasing. More distant samples use a filtered approximation of the density. Ground shadows integrate the same approximation from the layer floor.

The renderer tracks the shortest wrapped displacement of both the bulk volume and weather map. Reprojection subtracts that displacement before locating a sample in the previous frame. Changes in layer geometry, abrupt coverage changes, large wind steps and changes in light or effector counts invalidate history. A sudden change in sun direction, intensity or colour also refreshes all interleaved rays together. Smaller changes can take several frames to settle. The default sky filter uses bilinear sampling. Over opaque geometry the filter rejects taps behind the surface.

### High clouds and curvature

To add a thin deck above the main volume, set the following properties on the layer.

```csharp
var sky = new VolumetricCloudSettings().WithQuality(VolumetricCloudQuality.Medium) with
{
    HighClouds = new HighCloudLayer(Altitude: 7500f, Coverage: 0.65f, OpticalDepth: 0.25f),
    PlanetRadius = 6_371_000f
};
```

The upper deck is an optical sheet with its own coverage and vertical optical depth. It follows the weather map and casts a shadow. It has no internal volume. Keep its altitude above the lower ceiling and within the ray horizon. Set it to null to omit it. Direct light warms and fades at low solar elevations. Cloud shadows fade as the sun reaches the horizon.

A positive radius bends both layers around a local tangent plane. The approximation adds horizontal distance squared divided by twice the radius to the altitude of a sample. It is intended for local views and requires a radius of at least four times the ray horizon. Zero selects flat layers.

## Quality and lifetime

| Tier | Pixels per ray along each axis | View samples at most | Sun samples at most | Interleaved |
| --- | ---: | ---: | ---: | --- |
| Light | 4 | 48 | 4 | Yes |
| Medium | 4 | 80 | 7 | Yes |
| Reference | 2 | 128 | 12 | No |

The presets share a 61.44 km horizon. The defaults now use a layer from 1,100 to 4,300 metres. The default coverage is 0.56 and the extinction coefficient is 6 per kilometre. Altitude trims the silhouette toward the crown, and ambient light decreases toward the base. Recheck density, wind speeds and coverage when migrating an existing pack. Curl and altitude profiles require RGBA data.

Set `VolumetricClouds` to null to stop drawing. The renderer retains uploaded textures for reuse until disposal. Before the first use, the scene and fog share a white fallback. Publish with `-p:SmokeVolumetricClouds=false` to exclude the Vulkan implementation and shader resources.

## GPU check

Run `dotnet run -c Release --file tools/Benchmarks/Smoke.Clouds.Bench.cs` on a Vulkan desktop. Set `SMOKE_VULKAN_VALIDATION=1` for a separate validation run. The tool opens a 961 by 541 window and closes automatically. Each stage discards 30 frames and collects up to 70 distinct GPU timestamps. It reports whole-frame median and p95 times including cloud shadows. Compare runs on the same GPU with matching validation, quality and power settings.

The byte count sums Vulkan image memory requirements for the ray targets, noise and shadow map. It includes alignment and excludes buffers, shared resources and driver bookkeeping. The five ray targets use 52 bytes per ray before alignment. The march reads reduced scene depth and then writes the first cloud distance in the same pixel for temporal antialiasing. The composite uses the current geometry history directly.

After timing, the tool reads back clear sky, the volume alone, the upper deck alone and clear sky again. It checks for both lit and shaded regions against the clear reference above the horizon, excluding the central marker. It fails on missing layers, lost contrast, persistent history, insufficient timing samples or validation diagnostics. This checks gross image changes, not exact pixel equivalence between drivers.

## Implementation history

The pre-PR renderer at `e6b6255` was described as a port of SunshineClouds2 by David House. This revision replaces the field generation, sampling, lighting, depth reduction, history and composite algorithms. It retains the Smoke pack format, public renderer contracts, Vulkan resource infrastructure and weather integration. The field generator uses no downloaded textures or third-party shader source. The existing fog integrator remains separate. The earlier fog settings comment described Godot as a visual reference. This history does not establish the provenance of material predating the initial repository import.
