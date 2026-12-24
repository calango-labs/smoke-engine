// xy are the index offset and count. Direct lighting never reads the cluster buffer.
// shadow.localLightCount.z encodes: bit 0 = clustered (1 or 3), bit 1 = all lights are unshadowed circular point lights (2 or 3).
bool localLightsClustered() {
    return (int(shadow.localLightCount.z + 0.5) & 1) != 0;
}

bool localLightsAllSimplePoints() {
    return shadow.localLightCount.z >= 1.5;
}

uvec2 localLightClusterRange(vec3 position) {
    uvec2 tile = uvec2(clamp(floor(gl_FragCoord.xy * clusterGrid.depthParams.zw),
        vec2(0.0), vec2(float(clusterGrid.gridInfo.x - 1u), float(clusterGrid.gridInfo.y - 1u))));
    float nearZ = max(clusterGrid.depthParams.x, 1e-4);
    float viewDepth = max(-(clusterGrid.viewMatrix * vec4(position, 1.0)).z, nearZ);
    uint sliceZ = uint(clamp(floor(log2(viewDepth / nearZ) * clusterGrid.depthParams.y),
        0.0, float(clusterGrid.gridInfo.z - 1u)));
    uint clusterIndex = (sliceZ * clusterGrid.gridInfo.y + tile.y) * clusterGrid.gridInfo.x + tile.x;
    return clusterGrid.cells[clusterIndex];
}

uvec2 localLightRange(vec3 position, uint count) {
    if (!localLightsClustered())
        return uvec2(0u, count);
    return localLightClusterRange(position);
}

uint localLightIndex(uint offset, uint i) {
    if (!localLightsClustered())
        return i;
    return clusterGrid.indices[offset + i];
}
