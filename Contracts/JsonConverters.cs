using System.Text.Json;
using System.Text.Json.Serialization;

namespace TokenFlow.Api.Contracts;

public sealed class BusinessModeJsonConverter : JsonConverter<BusinessMode>
{
  public override BusinessMode Read(
      ref Utf8JsonReader reader,
      Type typeToConvert,
      JsonSerializerOptions options)
  {
    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var num))
      return (BusinessMode)num;

    if (reader.TokenType == JsonTokenType.String)
    {
      var raw = reader.GetString()?.Trim().ToLowerInvariant();
      return raw switch
      {
        "queue_only" or "queueonly" => BusinessMode.QueueOnly,
        "order_queue" or "orderqueue" => BusinessMode.OrderQueue,
        _ => throw new JsonException($"Unknown BusinessMode value: '{raw}'.")
      };
    }

    throw new JsonException($"Unexpected token {reader.TokenType} for BusinessMode.");
  }

  public override void Write(
      Utf8JsonWriter writer,
      BusinessMode value,
      JsonSerializerOptions options)
  {
    var wire = value == BusinessMode.OrderQueue ? "order_queue" : "queue_only";
    writer.WriteStringValue(wire);
  }
}
