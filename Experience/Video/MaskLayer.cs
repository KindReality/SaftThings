namespace Experience;

// Mask rendering for media cutouts, the global outside mask and background fades.
internal sealed class MaskLayer(GraphicsResources graphics) : IDisposable
{
    private readonly PolygonMesh _mesh = new(graphics);
    public void Draw(PointOptions shape, bool inverse = false, bool cutout = false, double opacity = 1)
    {
        _mesh.Configure(shape,inverse);
        if (_mesh.Count > 0) graphics.DrawMask(_mesh.Vertices!,_mesh.Count,cutout,opacity);
    }
    public void Dispose() => _mesh.Dispose();
}
