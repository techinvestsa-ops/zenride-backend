namespace Izigo.Application.Features.Sharing.Helpers;

/// <summary>Distances on a city scale.</summary>
public static class GeoLine
{
    private const double MetresPerDegree = 111_320;

    public static double Metres(double lat1, double lng1, double lat2, double lng2)
    {
        var y = (lat2 - lat1) * MetresPerDegree;
        var x = (lng2 - lng1) * MetresPerDegree * Math.Cos((lat1 + lat2) / 2 * Math.PI / 180);
        return Math.Sqrt(x * x + y * y);
    }

    /// <summary>Distance to the nearest part of the line, not just its nearest corner.</summary>
    public static double MetresFrom(IReadOnlyList<(double Lat, double Lng)> line, double lat, double lng)
    {
        var cos = Math.Cos(lat * Math.PI / 180);
        (double X, double Y) Flat((double Lat, double Lng) p) =>
            ((p.Lng - lng) * MetresPerDegree * cos, (p.Lat - lat) * MetresPerDegree);

        var best = double.MaxValue;
        for (var i = 0; i + 1 < line.Count; i++)
        {
            var (ax, ay) = Flat(line[i]);
            var (bx, by) = Flat(line[i + 1]);
            var (dx, dy) = (bx - ax, by - ay);
            var length = dx * dx + dy * dy;
            var t = length == 0 ? 0 : Math.Clamp(-(ax * dx + ay * dy) / length, 0, 1);
            var (x, y) = (ax + t * dx, ay + t * dy);
            best = Math.Min(best, Math.Sqrt(x * x + y * y));
        }
        return best;
    }

    /// <summary>Google's encoded polyline. A damaged one gives an empty line.</summary>
    public static List<(double Lat, double Lng)> Decode(string? encoded)
    {
        var line = new List<(double, double)>();
        if (string.IsNullOrEmpty(encoded)) return line;
        int i = 0, lat = 0, lng = 0;
        while (i < encoded.Length)
        {
            if (!Next(ref lat) || !Next(ref lng)) return [];
            line.Add((lat / 1e5, lng / 1e5));
        }
        return line;

        bool Next(ref int value)
        {
            int shift = 0, result = 0, b;
            do
            {
                if (i >= encoded.Length || shift > 30) return false;
                b = encoded[i++] - 63;
                if (b is < 0 or > 63) return false;
                result |= (b & 0x1f) << shift;
                shift += 5;
            } while (b >= 0x20);
            value += (result & 1) != 0 ? ~(result >> 1) : result >> 1;
            return true;
        }
    }
}
