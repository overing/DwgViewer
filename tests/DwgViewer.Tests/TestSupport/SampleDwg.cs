using System.Runtime.CompilerServices;
using System.Text;

namespace DwgViewer.Tests.TestSupport;

/// <summary>
/// Resolves absolute paths to <c>dwg_samples/</c> + builds fake-header byte arrays
/// for endpoint tests that only need to satisfy the 6-byte AC1xxx pre-check.
/// </summary>
internal static class SampleDwg
{
    private static readonly string s_workspaceRoot = ComputeWorkspaceRoot();

    private static string ComputeWorkspaceRoot([CallerFilePath] string? caller = null)
    {
        var dir = Path.GetDirectoryName(caller!);
        while (dir is not null && !File.Exists(Path.Combine(dir, "DwgViewer.slnx")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException(
            "Cannot locate workspace root (DwgViewer.slnx) from " + caller);
    }

    public static string BlocksAndTablesMetric =>
        Path.Combine(s_workspaceRoot, "dwg_samples",
            "autodesk-support-technical-article", "blocks_and_tables_-_metric.dwg");

    public static string SingleLine2010 =>
        Path.Combine(s_workspaceRoot, "dwg_samples",
            "github-nextgis-dwg_samples", "line_2010.dwg");

    public static string SingleCircle2010 =>
        Path.Combine(s_workspaceRoot, "dwg_samples",
            "github-nextgis-dwg_samples", "circle_2010.dwg");

    public static string SingleArc2010 =>
        Path.Combine(s_workspaceRoot, "dwg_samples",
            "github-nextgis-dwg_samples", "arc_2010.dwg");

    public static string SingleEllipse2010 =>
        Path.Combine(s_workspaceRoot, "dwg_samples",
            "github-nextgis-dwg_samples", "ellipse_2010.dwg");

    public static string SinglePoint2010 =>
        Path.Combine(s_workspaceRoot, "dwg_samples",
            "github-nextgis-dwg_samples", "point2d_2010.dwg");

    public static string SinglePolyline2010 =>
        Path.Combine(s_workspaceRoot, "dwg_samples",
            "github-nextgis-dwg_samples", "polyline2d_line_2010.dwg");

    // Multi-entity fixtures used by wave 1–3 coverage tests.
    public static string CondominiumSkylight =>
        Path.Combine(s_workspaceRoot, "dwg_samples",
            "autodesk-support-technical-article",
            "visualization_-_condominium_with_skylight.dwg");

    public static string ArchitecturalMultileaders =>
        Path.Combine(s_workspaceRoot, "dwg_samples",
            "autodesk-support-technical-article",
            "architectural_-_annotation_scaling_and_multileaders.dwg");

    public static string Tablet =>
        Path.Combine(s_workspaceRoot, "dwg_samples",
            "autodesk-support-technical-article", "tablet.dwg");

    /// <summary>
    /// Builds a fake DWG body whose first 6 bytes are the given AC version code.
    /// Pads to 64 bytes total so multipart parsing has something to chew on.
    /// Will pass <see cref="ApiEndpoints"/>' header check but will fail when
    /// passed to a real ACadSharp <c>DwgReader</c>; tests must substitute
    /// <c>IDwgMapper</c> to avoid real parsing.
    /// </summary>
    public static byte[] FakeHeader(string acVersion, int totalSize = 64)
    {
        if (acVersion.Length < 6)
            throw new ArgumentException("AC version must be at least 6 chars (e.g. AC1032)", nameof(acVersion));
        var buf = new byte[totalSize];
        var bytes = Encoding.ASCII.GetBytes(acVersion);
        Buffer.BlockCopy(bytes, 0, buf, 0, 6);
        return buf;
    }
}
