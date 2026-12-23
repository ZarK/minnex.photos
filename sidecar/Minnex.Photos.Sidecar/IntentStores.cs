using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

internal enum IntentColumnKind
{
  Text,
  Integer,
  Real,
  Boolean,
  Json,
}

/// <summary>One column of an intent table and the JSON property it holds in a key's value.</summary>
/// <param name="FromKey">What the column holds when a value has no such property, read from the key: a value written before the column was kept.</param>
internal sealed record IntentColumn(string Column, string Property, IntentColumnKind Kind, Func<IntentKey, JsonNode?>? FromKey = null);

/// <summary>
/// Reads and writes the current value of intent keys in one table. A value is canonical JSON
/// text: the same value always has the same text, so a change's before and after compare and
/// restore exactly. Null means the key has no user value.
/// </summary>
internal interface IIntentValueStore
{
  string? Read(IntentSqlContext ctx, IntentKey key);

  /// <summary>
  /// Writes the value, or removes the user value when it is null, and records the change that set
  /// it. <paramref name="exists"/> says whether the key had a user value before.
  /// </summary>
  void Write(IntentWriteContext ctx, IntentKey key, string? value, string? setterChangeId, bool exists);

  /// <summary>The canonical text of a value a command gives, or null.</summary>
  string? Canonical(JsonNode? value);
}

internal static class IntentJson
{
  public static readonly JsonSerializerOptions Options = new()
  {
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
  };

  public static string Text(JsonNode node) => node.ToJsonString(Options);

  public static JsonNode? Parse(string? text) => text is null ? null : JsonNode.Parse(text);

  /// <summary>Canonical JSON of an object value: the store's properties in its column order, without nulls.</summary>
  public static string? CanonicalObject(JsonNode? value, IReadOnlyList<IntentColumn> columns)
  {
    if (value is null)
    {
      return null;
    }

    if (value is not JsonObject source)
    {
      throw new InvalidOperationException("An intent value of this key must be a JSON object.");
    }

    var target = new JsonObject();
    foreach (var column in columns)
    {
      if (source[column.Property] is { } property)
      {
        target[column.Property] = Convert(property, column.Kind);
      }
    }

    return Text(target);
  }

  public static string? CanonicalScalar(JsonNode? value, IntentColumnKind kind) =>
      value is null ? null : Text(Convert(value, kind));

  public static JsonNode Convert(JsonNode value, IntentColumnKind kind)
  {
    var element = Element(value);
    return kind switch
    {
      IntentColumnKind.Text => JsonValue.Create(element.GetString()!)!,
      IntentColumnKind.Integer => JsonValue.Create(element.GetInt64())!,
      IntentColumnKind.Real => JsonValue.Create(element.GetDouble())!,
      IntentColumnKind.Boolean => JsonValue.Create(element.GetBoolean())!,
      _ => JsonNode.Parse(element.GetRawText())!,
    };
  }

  public static object ToParameter(JsonNode? value, IntentColumnKind kind)
  {
    if (value is null)
    {
      return DBNull.Value;
    }

    var element = Element(value);
    return kind switch
    {
      IntentColumnKind.Text => element.GetString()!,
      IntentColumnKind.Integer => element.GetInt64(),
      IntentColumnKind.Real => element.GetDouble(),
      IntentColumnKind.Boolean => element.GetBoolean() ? 1L : 0L,
      _ => Text(value),
    };
  }

  /// <summary>The JSON element of a node, whether it was parsed or built from a CLR value.</summary>
  public static JsonElement Element(JsonNode value) =>
      value is JsonValue jsonValue && jsonValue.TryGetValue<JsonElement>(out var element)
          ? element
          : JsonSerializer.SerializeToElement(value);

  public static JsonNode? FromReader(SqliteDataReader reader, int ordinal, IntentColumnKind kind)
  {
    if (reader.IsDBNull(ordinal))
    {
      return null;
    }

    return kind switch
    {
      IntentColumnKind.Text => JsonValue.Create(reader.GetString(ordinal)),
      IntentColumnKind.Integer => JsonValue.Create(reader.GetInt64(ordinal)),
      IntentColumnKind.Real => JsonValue.Create(reader.GetDouble(ordinal)),
      IntentColumnKind.Boolean => JsonValue.Create(reader.GetInt64(ordinal) != 0),
      _ => JsonNode.Parse(reader.GetString(ordinal)),
    };
  }
}

/// <summary>
/// A table with one row per key: the row holds the key's value and the change that set it. No
/// row means no user value. Examples: the capture time of a minnex item, a keyword of a minnex
/// item, a member of a home.
/// </summary>
internal sealed class IntentRowStore : IIntentValueStore
{
  private readonly string table;
  private readonly IReadOnlyList<(string Column, Func<IntentKey, string> Value)> keyColumns;
  private readonly IReadOnlyList<(string Column, object Value)> fixedColumns;
  private readonly IReadOnlyList<IntentColumn> valueColumns;
  private readonly string? wholeValueColumn;
  private readonly string changeIdColumn;
  private readonly IReadOnlyList<(string Column, Func<IntentWriteContext, object?> Value)> insertColumns;
  private readonly IReadOnlyList<(string Column, Func<IntentWriteContext, object?> Value)> updateColumns;
  private readonly string readSql;
  private readonly string updateSql;
  private readonly string insertSql;
  private readonly string deleteSql;

  /// <param name="keyColumns">The columns that identify the row, and how each is read from the key.</param>
  /// <param name="fixedColumns">Columns with one value for every row this store owns (for example <c>source = 'user'</c>).</param>
  /// <param name="valueColumns">The columns of an object value; empty with <paramref name="wholeValueColumn"/>.</param>
  /// <param name="wholeValueColumn">A JSON column that holds the whole value.</param>
  /// <param name="insertColumns">Columns written when the row is created (for example <c>added_at</c>).</param>
  /// <param name="updateColumns">Columns written on every write (for example <c>updated_at</c>).</param>
  public IntentRowStore(
      string table,
      IReadOnlyList<(string Column, Func<IntentKey, string> Value)> keyColumns,
      IReadOnlyList<IntentColumn> valueColumns,
      IReadOnlyList<(string Column, object Value)>? fixedColumns = null,
      string? wholeValueColumn = null,
      string changeIdColumn = "change_id",
      IReadOnlyList<(string Column, Func<IntentWriteContext, object?> Value)>? insertColumns = null,
      IReadOnlyList<(string Column, Func<IntentWriteContext, object?> Value)>? updateColumns = null)
  {
    this.table = table;
    this.keyColumns = keyColumns;
    this.fixedColumns = fixedColumns ?? Array.Empty<(string, object)>();
    this.valueColumns = valueColumns;
    this.wholeValueColumn = wholeValueColumn;
    this.changeIdColumn = changeIdColumn;
    this.insertColumns = insertColumns ?? Array.Empty<(string, Func<IntentWriteContext, object?>)>();
    this.updateColumns = updateColumns ?? Array.Empty<(string, Func<IntentWriteContext, object?>)>();

    var where = string.Join(" AND ", this.keyColumns.Select((column, index) => $"{column.Column} = $k{index}")
        .Concat(this.fixedColumns.Select((column, index) => $"{column.Column} = $f{index}")));
    var valueNames = ValueColumnNames().ToArray();
    // A presence-only row (a rejection, a deferral) has no value columns; its value is {}.
    readSql = $"SELECT {(valueNames.Length == 0 ? "1" : string.Join(", ", valueNames))} FROM {table} WHERE {where};";
    var sets = valueNames.Select((column, index) => $"{column} = $v{index}")
        .Append($"{changeIdColumn} = $changeId")
        .Concat(this.updateColumns.Select((column, index) => $"{column.Column} = $u{index}"));
    updateSql = $"UPDATE {table} SET {string.Join(", ", sets)} WHERE {where};";
    var insertNames = this.keyColumns.Select(column => column.Column)
        .Concat(this.fixedColumns.Select(column => column.Column))
        .Concat(valueNames)
        .Append(changeIdColumn)
        .Concat(this.insertColumns.Select(column => column.Column))
        .Concat(this.updateColumns.Select(column => column.Column));
    var insertValues = this.keyColumns.Select((_, index) => $"$k{index}")
        .Concat(this.fixedColumns.Select((_, index) => $"$f{index}"))
        .Concat(valueNames.Select((_, index) => $"$v{index}"))
        .Append("$changeId")
        .Concat(this.insertColumns.Select((_, index) => $"$i{index}"))
        .Concat(this.updateColumns.Select((_, index) => $"$u{index}"));
    insertSql = $"INSERT INTO {table} ({string.Join(", ", insertNames)}) VALUES ({string.Join(", ", insertValues)});";
    deleteSql = $"DELETE FROM {table} WHERE {where};";
  }

  public string? Read(IntentSqlContext ctx, IntentKey key)
  {
    var command = ctx.Command(readSql);
    BindWhere(command, key);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return null;
    }

    if (wholeValueColumn is not null)
    {
      return IntentJson.Text(JsonNode.Parse(reader.GetString(0))!);
    }

    var value = new JsonObject();
    for (var index = 0; index < valueColumns.Count; index++)
    {
      if (IntentJson.FromReader(reader, index, valueColumns[index].Kind) is { } property)
      {
        value[valueColumns[index].Property] = property;
      }
    }

    return IntentJson.Text(value);
  }

  public void Write(IntentWriteContext ctx, IntentKey key, string? value, string? setterChangeId, bool exists)
  {
    if (value is null)
    {
      if (exists)
      {
        var delete = ctx.Command(deleteSql);
        BindWhere(delete, key);
        delete.ExecuteNonQuery();
      }

      return;
    }

    var node = JsonNode.Parse(value);
    if (exists)
    {
      var update = ctx.Command(updateSql);
      BindWhere(update, key);
      BindValues(update, ctx, key, node, setterChangeId);
      update.ExecuteNonQuery();
      return;
    }

    var insert = ctx.Command(insertSql);
    BindWhere(insert, key);
    BindValues(insert, ctx, key, node, setterChangeId);
    for (var index = 0; index < insertColumns.Count; index++)
    {
      insert.Parameters.AddWithValue($"$i{index}", insertColumns[index].Value(ctx) ?? DBNull.Value);
    }

    insert.ExecuteNonQuery();
  }

  public string? Canonical(JsonNode? value) => wholeValueColumn is not null
      ? value is null ? null : IntentJson.Text(value)
      : IntentJson.CanonicalObject(value, valueColumns);

  private IEnumerable<string> ValueColumnNames() => wholeValueColumn is not null
      ? new[] { wholeValueColumn }
      : valueColumns.Select(column => column.Column);

  private void BindWhere(SqliteCommand command, IntentKey key)
  {
    for (var index = 0; index < keyColumns.Count; index++)
    {
      command.Parameters.AddWithValue($"$k{index}", keyColumns[index].Value(key));
    }

    for (var index = 0; index < fixedColumns.Count; index++)
    {
      command.Parameters.AddWithValue($"$f{index}", fixedColumns[index].Value);
    }
  }

  private void BindValues(SqliteCommand command, IntentWriteContext ctx, IntentKey key, JsonNode? node, string? setterChangeId)
  {
    if (wholeValueColumn is not null)
    {
      command.Parameters.AddWithValue("$v0", IntentJson.Text(node!));
    }
    else
    {
      for (var index = 0; index < valueColumns.Count; index++)
      {
        var column = valueColumns[index];
        command.Parameters.AddWithValue($"$v{index}", IntentJson.ToParameter(node?[column.Property] ?? column.FromKey?.Invoke(key), column.Kind));
      }
    }

    command.Parameters.AddWithValue("$changeId", (object?)setterChangeId ?? DBNull.Value);
    for (var index = 0; index < updateColumns.Count; index++)
    {
      command.Parameters.AddWithValue($"$u{index}", updateColumns[index].Value(ctx) ?? DBNull.Value);
    }
  }
}

/// <summary>
/// A table with one row per entity (a person, a home, an album). Each field is its own key; a
/// row is created with the first field written and is never deleted. The field <c>state</c> says
/// whether the entity exists: a row whose state is null was created and then undone.
/// </summary>
internal sealed class IntentEntityStore
{
  private readonly string table;
  private readonly Dictionary<string, IntentEntityFieldStore> fields = new(StringComparer.Ordinal);
  private readonly IReadOnlyList<(string Column, Func<IntentWriteContext, object?> Value)> insertColumns;
  private readonly string insertSql;

  public IntentEntityStore(
      string table,
      IReadOnlyList<(string Field, IReadOnlyList<IntentColumn> Columns, bool Scalar)> fields,
      IReadOnlyList<(string Column, Func<IntentWriteContext, object?> Value)>? insertColumns = null)
  {
    this.table = table;
    this.insertColumns = insertColumns ?? Array.Empty<(string, Func<IntentWriteContext, object?>)>();
    var names = new[] { "id", "created_at", "updated_at" }.Concat(this.insertColumns.Select(column => column.Column));
    var values = new[] { "$id", "$now", "$now" }.Concat(this.insertColumns.Select((_, index) => $"$i{index}"));
    insertSql = $"INSERT OR IGNORE INTO {table} ({string.Join(", ", names)}) VALUES ({string.Join(", ", values)});";
    foreach (var (field, columns, scalar) in fields)
    {
      this.fields[field] = new IntentEntityFieldStore(this, columns, scalar);
    }
  }

  public string Table => table;

  public IEnumerable<string> FieldNames => fields.Keys;

  public IIntentValueStore Field(string field) =>
      fields.TryGetValue(field, out var store)
          ? store
          : throw new InvalidOperationException($"'{table}' has no intent field '{field}'.");

  private void EnsureRow(IntentWriteContext ctx, string id)
  {
    var insert = ctx.Command(insertSql);
    insert.Parameters.AddWithValue("$id", id);
    insert.Parameters.AddWithValue("$now", ctx.Now);
    for (var index = 0; index < insertColumns.Count; index++)
    {
      insert.Parameters.AddWithValue($"$i{index}", insertColumns[index].Value(ctx) ?? DBNull.Value);
    }

    insert.ExecuteNonQuery();
  }

  private sealed class IntentEntityFieldStore : IIntentValueStore
  {
    private readonly IntentEntityStore owner;
    private readonly IReadOnlyList<IntentColumn> columns;
    private readonly bool scalar;
    private readonly string readSql;
    private readonly string updateSql;

    public IntentEntityFieldStore(IntentEntityStore owner, IReadOnlyList<IntentColumn> columns, bool scalar)
    {
      this.owner = owner;
      this.columns = columns;
      this.scalar = scalar;
      readSql = $"SELECT {string.Join(", ", columns.Select(column => column.Column))} FROM {owner.table} WHERE id = $id;";
      updateSql = $"UPDATE {owner.table} SET {string.Join(", ", columns.Select((column, index) => $"{column.Column} = $v{index}"))}, updated_at = $now WHERE id = $id;";
    }

    public string? Read(IntentSqlContext ctx, IntentKey key)
    {
      var command = ctx.Command(readSql);
      command.Parameters.AddWithValue("$id", key.TargetId);
      using var reader = command.ExecuteReader();
      if (!reader.Read())
      {
        return null;
      }

      if (scalar)
      {
        return IntentJson.FromReader(reader, 0, columns[0].Kind) is { } value ? IntentJson.Text(value) : null;
      }

      var result = new JsonObject();
      for (var index = 0; index < columns.Count; index++)
      {
        if (IntentJson.FromReader(reader, index, columns[index].Kind) is { } property)
        {
          result[columns[index].Property] = property;
        }
      }

      return result.Count == 0 ? null : IntentJson.Text(result);
    }

    public void Write(IntentWriteContext ctx, IntentKey key, string? value, string? setterChangeId, bool exists)
    {
      owner.EnsureRow(ctx, key.TargetId);
      var node = IntentJson.Parse(value);
      var update = ctx.Command(updateSql);
      update.Parameters.AddWithValue("$id", key.TargetId);
      update.Parameters.AddWithValue("$now", ctx.Now);
      for (var index = 0; index < columns.Count; index++)
      {
        var part = scalar ? node : node?[columns[index].Property];
        update.Parameters.AddWithValue($"$v{index}", IntentJson.ToParameter(part, columns[index].Kind));
      }

      update.ExecuteNonQuery();
    }

    public string? Canonical(JsonNode? value) => scalar
        ? IntentJson.CanonicalScalar(value, columns[0].Kind)
        : IntentJson.CanonicalObject(value, columns);
  }
}

/// <summary>
/// <c>file_copy_intent</c>: three independent fields of one file copy, each with the change that
/// set it. The row goes when all three are back at their defaults.
/// </summary>
internal sealed class IntentFileCopyStore : IIntentValueStore
{
  private readonly string valueColumn;
  private readonly string changeColumn;
  private readonly bool flag;

  private IntentFileCopyStore(string valueColumn, string changeColumn, bool flag)
  {
    this.valueColumn = valueColumn;
    this.changeColumn = changeColumn;
    this.flag = flag;
  }

  /// <summary>Set aside: <c>true</c>, or no user value.</summary>
  public static IntentFileCopyStore SetAside { get; } = new("set_aside", "set_aside_change_id", flag: true);

  /// <summary>Quarter turns to the right: 1 to 3, or no user value.</summary>
  public static IntentFileCopyStore QuarterTurns { get; } = new("quarter_turns", "turn_change_id", flag: false);

  /// <summary>Marked as an edit: <c>true</c>, or no user value.</summary>
  public static IntentFileCopyStore MarkedEdit { get; } = new("marked_edit", "marked_edit_change_id", flag: true);

  public string? Read(IntentSqlContext ctx, IntentKey key)
  {
    var command = ctx.Command($"SELECT {valueColumn} FROM file_copy_intent WHERE file_copy_id = $id;");
    command.Parameters.AddWithValue("$id", key.TargetId);
    var value = command.ExecuteScalar();
    if (value is null or DBNull)
    {
      return null;
    }

    var number = Convert.ToInt64(value, CultureInfo.InvariantCulture);
    return number == 0 ? null : flag ? "true" : number.ToString(CultureInfo.InvariantCulture);
  }

  public void Write(IntentWriteContext ctx, IntentKey key, string? value, string? setterChangeId, bool exists)
  {
    var insert = ctx.Command("INSERT OR IGNORE INTO file_copy_intent (file_copy_id) VALUES ($id);");
    insert.Parameters.AddWithValue("$id", key.TargetId);
    insert.ExecuteNonQuery();
    var number = value is null ? 0L : flag ? 1L : long.Parse(value, CultureInfo.InvariantCulture);
    var update = ctx.Command($"UPDATE file_copy_intent SET {valueColumn} = $value, {changeColumn} = $changeId WHERE file_copy_id = $id;");
    update.Parameters.AddWithValue("$id", key.TargetId);
    update.Parameters.AddWithValue("$value", number);
    update.Parameters.AddWithValue("$changeId", value is null ? DBNull.Value : (object?)setterChangeId ?? DBNull.Value);
    update.ExecuteNonQuery();
    var delete = ctx.Command("DELETE FROM file_copy_intent WHERE file_copy_id = $id AND set_aside = 0 AND quarter_turns = 0 AND marked_edit = 0;");
    delete.Parameters.AddWithValue("$id", key.TargetId);
    delete.ExecuteNonQuery();
  }

  public string? Canonical(JsonNode? value)
  {
    if (value is null)
    {
      return null;
    }

    var element = IntentJson.Element(value);
    if (flag)
    {
      return element.GetBoolean() ? "true" : null;
    }

    var turns = element.GetInt64();
    return turns is >= 1 and <= 3 ? turns.ToString(CultureInfo.InvariantCulture) : null;
  }
}
