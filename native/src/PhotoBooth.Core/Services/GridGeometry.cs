namespace PhotoBooth.Core.Services;

public readonly record struct GridMetrics(int Cols, double TileSize, double Stride);

public readonly record struct VirtualRange(
    int StartRow,
    int EndRow,
    int StartIndex,
    int EndIndex,
    int TotalRows,
    double ContentHeight);

public readonly record struct GridAnchor(int Index, double Frac, double ViewY);

/// <summary>
/// 虚拟照片网格纯数学几何计算（与 Electron 版 2px 密铺左右对称边距、锚定缩放完全一致）
/// </summary>
public static class GridGeometry
{
    public const int CellMin = 96;
    public const int CellMax = 320;
    public const int CellDefault = 132;
    public const double GridGap = 2.0;
    public const int OverscanRows = 5;

    public static int ClampCell(double value) =>
        Math.Min(CellMax, Math.Max(CellMin, (int)Math.Round(value)));

    public static GridMetrics ComputeMetrics(double containerWidth, int cell, double gap = GridGap)
    {
        var innerW = Math.Max(0.0, containerWidth - gap * 2.0);
        if (innerW <= 0.0) return new GridMetrics(1, cell, cell + gap);
        var cols = Math.Max(1, (int)Math.Floor((innerW + gap) / (cell + gap)));
        var tileSize = (innerW - (cols - 1) * gap) / cols;
        return new GridMetrics(cols, tileSize, tileSize + gap);
    }

    public static double ComputeMaxScroll(int itemCount, GridMetrics metrics, double viewportHeight)
    {
        if (itemCount <= 0 || metrics.Cols <= 0 || metrics.Stride <= 0) return 0.0;
        var totalRows = (int)Math.Ceiling((double)itemCount / metrics.Cols);
        var contentHeight = totalRows > 0 ? totalRows * metrics.Stride - GridGap : 0.0;
        return Math.Max(0.0, contentHeight - Math.Max(0.0, viewportHeight));
    }

    public static VirtualRange ComputeVirtualRange(
        int itemCount,
        GridMetrics metrics,
        double scrollTop,
        double viewportHeight,
        int overscanRows = OverscanRows)
    {
        var totalRows = itemCount > 0 && metrics.Cols > 0
            ? (int)Math.Ceiling((double)itemCount / metrics.Cols)
            : 0;
        var contentHeight = totalRows > 0 ? totalRows * metrics.Stride - GridGap : 0.0;
        if (totalRows == 0 || metrics.Stride <= 0)
        {
            return new VirtualRange(0, -1, 0, 0, 0, 0);
        }

        var safeViewH = Math.Max(viewportHeight, metrics.Stride * 4.0);
        var maxScroll = Math.Max(0.0, contentHeight - safeViewH);
        var clamped = Math.Min(Math.Max(0.0, scrollTop), maxScroll);
        var startRow = Math.Max(0, (int)Math.Floor(clamped / metrics.Stride) - overscanRows);
        var endRow = Math.Min(
            totalRows - 1,
            (int)Math.Ceiling((clamped + safeViewH) / metrics.Stride) + overscanRows);
        var startIndex = startRow * metrics.Cols;
        var endIndex = Math.Min(itemCount, (endRow + 1) * metrics.Cols);
        return new VirtualRange(startRow, endRow, startIndex, endIndex, totalRows, contentHeight);
    }

    public static double ComputeAnchoredScrollTop(
        GridAnchor? anchor,
        int itemCount,
        GridMetrics nextMetrics,
        double currentScrollTop,
        double viewportHeight)
    {
        var maxScroll = ComputeMaxScroll(itemCount, nextMetrics, viewportHeight);
        if (anchor is { } a && a.Index >= 0 && a.Index < itemCount && nextMetrics.Stride > 0)
        {
            var row = a.Index / nextMetrics.Cols;
            var raw = row * nextMetrics.Stride + a.Frac * nextMetrics.TileSize - a.ViewY;
            return Math.Min(maxScroll, Math.Max(0.0, raw));
        }
        return Math.Min(maxScroll, Math.Max(0.0, currentScrollTop));
    }
}
