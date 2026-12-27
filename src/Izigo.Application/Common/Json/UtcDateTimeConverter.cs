using System.Text.Json;
using System.Text.Json.Serialization;

namespace Izigo.Application.Common.Json;

/// <summary>
/// Every stored time is UTC, but SQL Server returns it without saying so and it
/// went out with no "Z". Phones then read it as local time, so a waiting timer
/// could show hours. Nullable values use this converter too.
/// </summary>
public class UtcDateTimeConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.GetDateTime();

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value);
}
