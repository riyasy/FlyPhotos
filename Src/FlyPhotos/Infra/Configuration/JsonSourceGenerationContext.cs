using System.Collections.Generic;
using System.Text.Json.Serialization;
using FlyPhotos.Core.Model;

namespace FlyPhotos.Infra.Configuration;

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(SettingsWrapper))]
[JsonSerializable(typeof(RawDecoder[]))]
[JsonSerializable(typeof(Dictionary<string, List<string>>))]
public partial class JsonSourceGenerationContext : JsonSerializerContext
{
}