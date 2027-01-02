using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Simulation;

/// <summary>Draws a <see cref="ClothSimulation"/> in a <see cref="GameScene"/>, with shadows and motion blur.</summary>
/// <remarks>
/// In each fixed step, call <see cref="ClothSimulation.Step"/> and then <see cref="Commit"/>. Use it from the scene's owning thread.
/// Updates do not allocate. Commit places <see cref="Entity"/>, so the game controls only its visibility.
/// Each cloth has its own mesh. After removing <see cref="Entity"/>, <see cref="GameScene.RemoveUnusedVisuals"/> releases it.
/// </remarks>
public sealed class ClothEntity
{
    private readonly GameScene _scene;

    /// <summary>Adds the cloth to a scene, during loading or while the game runs.</summary>
    /// <param name="scene">The scene that draws it.</param>
    /// <param name="simulation">The cloth, with at most <see cref="SkinnedMeshData.MaximumJoints"/> particles.</param>
    /// <param name="material">
    /// The surface. Both sides are always drawn. Texture coordinates go from 0 to 1 along the columns and the rows.
    /// </param>
    /// <param name="subdivisions">The drawn cells along each side of a simulated cell. More of them make the folds rounder.</param>
    /// <param name="images">The images referenced by <paramref name="textures"/>.</param>
    /// <param name="textures">The textures referenced by the material.</param>

    public ClothEntity(GameScene scene, ClothSimulation simulation, in MeshMaterial material, int subdivisions = 2,
        ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(simulation);
        ArgumentOutOfRangeException.ThrowIfLessThan(subdivisions, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(subdivisions, 8);
        if (simulation.Positions.Length > SkinnedMeshData.MaximumJoints)
            throw new ArgumentException($"Cloth is drawn with at most {SkinnedMeshData.MaximumJoints} particles, but it has {simulation.Positions.Length}.", nameof(simulation));
        _scene = scene;
        Simulation = simulation;
        // The entity sits in the middle of the cloth. No particle is farther from it along an axis than half the cloth's diagonal,
        // plus room for some stretch.
        var reach = new Vector3(new Vector2(simulation.Width, simulation.Length).Length() * 0.6f);
        Entity = scene.AddSkinned(new SkinnedVisual(CreateMesh(simulation, material with { DoubleSided = true }, subdivisions),
            -reach, reach, images, textures));
        Commit();
    }

    /// <summary>The entity that draws the cloth.</summary>
    public Entity Entity { get; }
    public ClothSimulation Simulation { get; }

    /// <summary>Draws the current shape of the simulation from the next frame on.</summary>
    public void Commit()
    {
        var positions = Simulation.Positions;
        var columns = Simulation.Columns;
        var rows = Simulation.Rows;
        var (min, max) = (positions[0], positions[0]);
        foreach (var position in positions)
        {
            min = Vector3.Min(min, position);
            max = Vector3.Max(max, position);
        }
        var center = (min + max) * 0.5f;
        var palette = _scene.EditPalette(Entity);
        for (var row = 0; row < rows; row++)
        {
            for (var column = 0; column < columns; column++)
            {
                var index = row * columns + column;
                var right = positions[index + (column + 1 < columns ? 1 : 0)] - positions[index - (column > 0 ? 1 : 0)];
                var up = positions[index - (row > 0 ? columns : 0)] - positions[index + (row + 1 < rows ? columns : 0)];
                var normal = Vector3.Cross(right, up);
                // Cloth folded onto itself has no direction here. Keep the last one.
                if (normal.LengthSquared() > 1e-12f && right.LengthSquared() > 1e-12f)
                {
                    right = Vector3.Normalize(right);
                    normal = Vector3.Normalize(normal);
                    up = Vector3.Cross(normal, right);
                }
                else
                {
                    ref readonly var last = ref palette[index];
                    (right, up, normal) = (new(last.M11, last.M12, last.M13), new(last.M21, last.M22, last.M23), new(last.M31, last.M32, last.M33));
                }
                var rest = RestPosition(Simulation, column, row);
                var place = positions[index] - center - right * rest.X - up * rest.Y;
                palette[index] = new Matrix4x4(
                    right.X, right.Y, right.Z, 0f,
                    up.X, up.Y, up.Z, 0f,
                    normal.X, normal.Y, normal.Z, 0f,
                    place.X, place.Y, place.Z, 1f);
            }
        }
        var entity = Entity;
        entity.Position = center;
    }

    // At rest the cloth hangs in the XY plane, with the first row at the top and its front toward +Z.
    private static Vector3 RestPosition(ClothSimulation simulation, float column, float row) =>
        new(simulation.Width * column / (simulation.Columns - 1), -simulation.Length * row / (simulation.Rows - 1), 0f);

    private static SkinnedMeshData CreateMesh(ClothSimulation simulation, in MeshMaterial material, int subdivisions)
    {
        var columns = (simulation.Columns - 1) * subdivisions + 1;
        var rows = (simulation.Rows - 1) * subdivisions + 1;
        var vertices = new MeshVertex[columns * rows];
        var weights = new MeshSkinWeights[vertices.Length];
        for (var row = 0; row < rows; row++)
        {
            for (var column = 0; column < columns; column++)
            {
                var index = row * columns + column;
                var (x, y) = (column / (float)subdivisions, row / (float)subdivisions);
                var position = RestPosition(simulation, x, y);
                vertices[index] = new MeshVertex(position.X, position.Y, 0f, 1f, 1f, 1f, 0f, 0f, 1f,
                    column / (columns - 1f), row / (rows - 1f));

                var left = Math.Min((int)x, simulation.Columns - 2);
                var top = Math.Min((int)y, simulation.Rows - 2);
                var (right, down) = (x - left, y - top);
                var joint = top * simulation.Columns + left;
                weights[index] = new MeshSkinWeights(
                    (ushort)joint, (ushort)(joint + 1), (ushort)(joint + simulation.Columns), (ushort)(joint + simulation.Columns + 1),
                    (1f - right) * (1f - down), right * (1f - down), (1f - right) * down, right * down);
            }
        }

        var indices = new uint[(columns - 1) * (rows - 1) * 6];
        var write = 0;
        for (var row = 0; row + 1 < rows; row++)
        {
            for (var column = 0; column + 1 < columns; column++)
            {
                var a = (uint)(row * columns + column);
                var c = a + (uint)columns;
                ReadOnlySpan<uint> cell = [a, c, c + 1, a, c + 1, a + 1];
                cell.CopyTo(indices.AsSpan(write));
                write += cell.Length;
            }
        }
        var mesh = new MeshData("Cloth", vertices, indices, [new MeshPrimitive(0, (uint)indices.Length, 0)], [material]);
        return SkinnedMeshData.CreateFromOwnedArrays(mesh, weights, simulation.Positions.Length);
    }
}
