namespace PhotoBooth.Core.Services;

/// <summary>
/// WGS-84（GPS 标准坐标）→ GCJ-02（火星坐标，高德底图使用）。中国大陆境外不做偏移。
/// </summary>
public static class CoordTransform
{
    private const double Pi = Math.PI;
    private const double A = 6378245.0;
    private const double Ee = 0.006693421622965943;

    public static bool OutOfChina(double lng, double lat) =>
        lng < 72.004 || lng > 137.8347 || lat < 0.8293 || lat > 55.8271;

    private static double TransformLat(double x, double y)
    {
        var ret = -100.0 + 2.0 * x + 3.0 * y + 0.2 * y * y + 0.1 * x * y + 0.2 * Math.Sqrt(Math.Abs(x));
        ret += ((20.0 * Math.Sin(6.0 * x * Pi) + 20.0 * Math.Sin(2.0 * x * Pi)) * 2.0) / 3.0;
        ret += ((20.0 * Math.Sin(y * Pi) + 40.0 * Math.Sin(y / 3.0 * Pi)) * 2.0) / 3.0;
        ret += ((160.0 * Math.Sin(y / 12.0 * Pi) + 320.0 * Math.Sin(y * Pi / 30.0)) * 2.0) / 3.0;
        return ret;
    }

    private static double TransformLng(double x, double y)
    {
        var ret = 300.0 + x + 2.0 * y + 0.1 * x * x + 0.1 * x * y + 0.1 * Math.Sqrt(Math.Abs(x));
        ret += ((20.0 * Math.Sin(6.0 * x * Pi) + 20.0 * Math.Sin(2.0 * x * Pi)) * 2.0) / 3.0;
        ret += ((20.0 * Math.Sin(x * Pi) + 40.0 * Math.Sin(x / 3.0 * Pi)) * 2.0) / 3.0;
        ret += ((150.0 * Math.Sin(x / 12.0 * Pi) + 300.0 * Math.Sin(x / 30.0 * Pi)) * 2.0) / 3.0;
        return ret;
    }

    /// <summary>返回 (Lng, Lat)</summary>
    public static (double Lng, double Lat) Wgs84ToGcj02(double lng, double lat)
    {
        if (OutOfChina(lng, lat)) return (lng, lat);
        var dLat = TransformLat(lng - 105.0, lat - 35.0);
        var dLng = TransformLng(lng - 105.0, lat - 35.0);
        var radLat = lat / 180.0 * Pi;
        var magic = Math.Sin(radLat);
        magic = 1.0 - Ee * magic * magic;
        var sqrtMagic = Math.Sqrt(magic);
        dLat = dLat * 180.0 / (A * (1.0 - Ee) / (magic * sqrtMagic) * Pi);
        dLng = dLng * 180.0 / (A / sqrtMagic * Math.Cos(radLat) * Pi);
        return (lng + dLng, lat + dLat);
    }
}
