
namespace Opc.Ua.Edge.Translator.Models
{
    using Newtonsoft.Json;
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// Reads a member that the W3C WoT Thing Description allows as a single text or as an array, such as the <c>op</c>
    /// of a form. It is always written as an array.
    /// </summary>
    public sealed class SingleOrArrayConverter<T> : JsonConverter<T[]>
    {
        public override T[] ReadJson(JsonReader reader, Type objectType, T[] existingValue, bool hasExistingValue, JsonSerializer serializer)
        {
            if (reader.TokenType == JsonToken.Null)
            {
                return null;
            }

            if (reader.TokenType == JsonToken.String)
            {
                return new T[] { serializer.Deserialize<T>(reader) };
            }

            if (reader.TokenType != JsonToken.StartArray)
            {
                throw new JsonSerializationException($"'{reader.Path}' must be text or an array, not {reader.TokenType}.");
            }

            var values = new List<T>();
            while (reader.Read() && reader.TokenType != JsonToken.EndArray)
            {
                values.Add(serializer.Deserialize<T>(reader));
            }

            return values.ToArray();
        }

        public override void WriteJson(JsonWriter writer, T[] value, JsonSerializer serializer)
        {
            writer.WriteStartArray();
            foreach (T item in value)
            {
                serializer.Serialize(writer, item);
            }

            writer.WriteEndArray();
        }
    }
}
