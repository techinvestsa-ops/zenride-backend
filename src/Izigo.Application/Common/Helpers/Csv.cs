using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Izigo.Application.Common.Helpers;

/// <summary>Turns the rows of a list screen into a file a spreadsheet opens.</summary>
public static class Csv
{
    /// <summary>The most rows one file holds. Narrow the dates to get the rest.</summary>
    public const int MaxRows = 10_000;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    /// <param name="response">What the list endpoint answers: { data: [...] }.</param>
    /// <param name="columns">The heading, and where the value sits in a row ("rider.name").</param>
    public static byte[] FromList(object response, params (string Heading, string Path)[] columns)
    {
        var rows = JsonSerializer.SerializeToElement(response, response.GetType(), Json).GetProperty("data");
        return Write(columns.Select(c => c.Heading), rows.EnumerateArray().Select(r => columns.Select(c => Read(r, c.Path))));
    }

    public static byte[] Write(IEnumerable<string> headings, IEnumerable<IEnumerable<object?>> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", headings.Select(h => Cell(h))));
        foreach (var row in rows) sb.AppendLine(string.Join(",", row.Select(Cell)));
        // The mark in front makes Excel read accents correctly.
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
    }

    private static object? Read(JsonElement row, string path)
    {
        foreach (var part in path.Split('.'))
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty(part, out row)) return null;
        return row.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.Number => row.GetDecimal(),
            JsonValueKind.True => "yes",
            JsonValueKind.False => "no",
            JsonValueKind.Array => string.Join(" ", row.EnumerateArray().Select(e => e.ToString())),
            _ => row.ToString()
        };
    }

    private static string Cell(object? value)
    {
        if (value is null) return "";
        if (value is DateTime at) return at.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        if (value is IFormattable number) return number.ToString(null, CultureInfo.InvariantCulture);
        var text = value.ToString() ?? "";
        // A name typed as "=..." would run as a formula when the file is opened.
        if (text.Length > 0 && "=+-@\t\r".Contains(text[0])) text = "'" + text;
        return text.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{text.Replace("\"", "\"\"")}\"" : text;
    }
}
