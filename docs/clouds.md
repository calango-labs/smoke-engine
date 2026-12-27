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

The compute pass clips the ray to the layer and the opaque scene. Empty intervals increase the next step size. Each occupied segment integrates Beer–Lambert attenuation with extinction in inverse kilometres. The lighting estimate uses a Henyey–Greenstein phase function and two weaker scattering terms. Secondary rays use a filtered approximation of the density. Ground shadows integrate the same approximation from the layer floor.

A second frame can reuse samples when projected depth, opacity and visibility agree. Changes in the number of lights or effectors and transitions through zero coverage or density invalidate the history. The final pass filters premultiplied radiance against scene depth. The model represents one planar layer and approximates multiple scattering. Rapid weather changes can take several frames to settle.

## Quality and lifetime

| Tier | Pixels per ray along each axis | View samples at most | Sun samples at most | Interleaved |
| --- | ---: | ---: | ---: | --- |
| Light | 4 | 48 | 4 | Yes |
| Medium | 4 | 80 | 7 | Yes |
| Reference | 2 | 128 | 12 | No |

The presets share a 61.44 km horizon. The defaults now use a layer from 1,100 to 4,300 metres. Recheck density, wind speeds and coverage when migrating an existing pack. Curl and altitude profiles require RGBA data.

Set `VolumetricClouds` to null to stop drawing. The renderer retains uploaded textures for reuse until disposal. Before the first use, the scene and fog share a white fallback. Publish with `-p:SmokeVolumetricClouds=false` to exclude the Vulkan implementation and shader resources.

## Implementation history

The pre-PR renderer at `e6b6255` was described as a port of SunshineClouds2 by David House. This revision replaces the field generation, sampling, lighting, depth reduction, history and composite algorithms. It retains the Smoke pack format, public renderer contracts, Vulkan resource infrastructure and weather integration. The field generator uses no downloaded textures or third-party shader source. The existing fog integrator remains separate. The earlier fog settings comment described Godot as a visual reference. This history does not establish the provenance of material predating the initial repository import.
