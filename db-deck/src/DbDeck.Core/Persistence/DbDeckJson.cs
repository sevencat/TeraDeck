using System.Text.Json;
using System.Text.Json.Serialization;
using DbDeck.Core.Models;

namespace DbDeck.Core.Persistence;

/// <summary>System.Text.Json 源生成上下文（NativeAOT 兼容，无反射序列化）。</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ConnectionConfig))]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(AppCustomUiColors))]
[JsonSerializable(typeof(List<ConnectionConfig>))]
[JsonSerializable(typeof(QueryResult))]
[JsonSerializable(typeof(ConnectionTestResult))]
[JsonSerializable(typeof(QueryHistoryItem))]
[JsonSerializable(typeof(List<QueryHistoryItem>))]
[JsonSerializable(typeof(SavedSqlItem))]
[JsonSerializable(typeof(List<SavedSqlItem>))]
public sealed partial class DbDeckJson : JsonSerializerContext
{
}
