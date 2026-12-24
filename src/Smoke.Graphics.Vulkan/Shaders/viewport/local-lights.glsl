// xy are the index offset and count. Direct lighting never reads the cluster buffer.
uvec2 localLightRange(vec3 position, uint count) {
    if (shadow.localLightCount.z < 0.5)
        return uvec2(0u, count);
    uvec2 tile = uvec2(clamp(floor(gl_FragCoord.xy * clusterGrid.depthParams.zw),
        vec2(0.0), vec2(float(clusterGrid.gridInfo.x - 1u), float(clusterGrid.gridInfo.y - 1u))));
    float nearZ = max(clusterGrid.depthParams.x, 1e-4);
    float viewDepth = max(-(clusterGrid.viewMatrix * vec4(position, 1.0)).z, nearZ);
    uint sliceZ = uint(clamp(floor(log(viewDepth / nearZ) * clusterGrid.depthParams.y),
        0.0, float(clusterGrid.gridInfo.z - 1u)));
    uint clusterIndex = (sliceZ * clusterGrid.gridInfo.y + tile.y) * clusterGrid.gridInfo.x + tile.x;
    uvec4 cell = clusterGrid.cells[clusterIndex];
    return cell.xy;
}

uint localLightIndex(uint offset, uint i) {
    if (shadow.localLightCount.z < 0.5)
        return i;
    return clusterGrid.indices[offset + i];
}
