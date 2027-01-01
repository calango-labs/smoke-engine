#!/usr/bin/env dotnet
#:property PublishAot=true
#:property IsAotCompatible=true
#:project ../../../src/Smoke.Core/Smoke.Core.csproj
#:project ../../../src/Smoke.Mathematics/Smoke.Mathematics.csproj

using System.Numerics;
using Smoke.Mathematics;

var projection = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 16f / 9f, 0.1f, 500f);
var view = Matrix4x4.CreateLookAt(new Vector3(0, 5, 10), Vector3.Zero, Vector3.UnitY);
var frustum = new ViewFrustum(view * projection);
var box = new BoundingBox3(new Vector3(-0.5f), new Vector3(0.5f));
var inside = 0;
for (var i = 0; i < 100; i++)
{
    var p = new Vector3((i % 10) - 5, 0, -i * 0.5f);
    if (frustum.Intersects(box, new Transform3(p, Quaternion.Identity, Vector3.One)))
        inside++;
}
Console.WriteLine($"coremath-ok inside={inside}");
