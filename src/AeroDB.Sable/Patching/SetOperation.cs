namespace AeroDB.Sable;

public enum OperationKind
{
    Set,
    Increment,
    Append,
    AppendIfNotExists,
    Insert,
    InsertIfNotExists,
    Remove,
    Duplicate,
    Rename,
    Delete
}

internal class SetOperation
{
    public string FieldName { get; }
    public object? Value { get; }
    public OperationKind Kind { get; }
    public string? OldName { get; }      // for Rename
    public string? TargetField { get; }  // for Duplicate
    public int? InsertIndex { get; }     // for Insert / InsertIfNotExists
    private readonly EnumStorage _enumStorage;

    public SetOperation(string fieldName, object? value, OperationKind kind,
        string? oldName = null, string? targetField = null, int? insertIndex = null,
        EnumStorage enumStorage = EnumStorage.AsString)
    {
        FieldName = fieldName;
        Value = value;
        Kind = kind;
        OldName = oldName;
        TargetField = targetField;
        InsertIndex = insertIndex;
        _enumStorage = enumStorage;
    }

    public string ToSurrealQL() => ToSurrealQL(FormatValue);

    internal string ToSurrealQL(Func<object?, string> formatValue)
    {
        var fieldName = Escape(FieldName);

        return Kind switch
        {
            OperationKind.Set => $"{fieldName} = {formatValue(Value)}",
            OperationKind.Increment => $"{fieldName} += {formatValue(Value)}",
            OperationKind.Append => $"{fieldName} = array::insert({fieldName}, {formatValue(Value)})",
            OperationKind.AppendIfNotExists => $"{fieldName} = {FormatAppendIfNotExists(formatValue)}",
            OperationKind.Insert => InsertIndex is null
                ? $"{fieldName} += [{formatValue(Value)}]"
                : $"{fieldName} = array::insert({fieldName}, {formatValue(Value)}, {InsertIndex})",
            OperationKind.InsertIfNotExists => $"{fieldName} = {FormatInsertIfNotExists(formatValue)}",
            OperationKind.Remove => $"{fieldName} = array::filter({fieldName}, |$value| $value != {formatValue(Value)})",
            OperationKind.Duplicate => $"{fieldName} = {Escape(TargetField!)}",
            OperationKind.Rename => $"DROP $_; ALTER TABLE $_ RENAME COLUMN {Escape(OldName!)} TO {fieldName}",
            OperationKind.Delete => $"{fieldName} = NONE",
            _ => throw new InvalidOperationException($"Unknown operation kind: {Kind}")
        };
    }

    private string FormatAppendIfNotExists(Func<object?, string> formatValue)
    {
        // array::add appends only when the value is not already present.
        var fieldName = Escape(FieldName);
        return $"array::add({fieldName}, {formatValue(Value)})";
    }

    private string FormatInsertIfNotExists(Func<object?, string> formatValue)
    {
        // IF array::find_index(field, value) IS NONE THEN array::insert(field, value, [index]) ELSE field END
        var fieldName = Escape(FieldName);
        var insertExpr = InsertIndex is null
            ? $"array::insert({fieldName}, {formatValue(Value)})"
            : $"array::insert({fieldName}, {formatValue(Value)}, {InsertIndex})";
        return $"IF {FuncFindIndex(formatValue)} IS NONE THEN {insertExpr} ELSE {fieldName} END";
    }

    private string FuncFindIndex(Func<object?, string> formatValue)
    {
        return $"array::find_index({Escape(FieldName)}, {formatValue(Value)})";
    }

    private static string Escape(string name)
    {
        if (name.StartsWith("`")) return name;
        return $"`{name}`";
    }

    internal string FormatValue(object? val) => val switch
    {
        null => "NONE",
        string s => $"'{s.Replace("'", "\\'")}'",
        bool b => b ? "true" : "false",
        int or long or short or byte or float or double or decimal =>
            ((IFormattable)val).ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        DateTime dt => $"d'{dt:yyyy-MM-ddTHH:mm:ss}'",
        DateTimeOffset dto => $"d'{dto:yyyy-MM-ddTHH:mm:ss}'",
        Guid guid => $"u'{guid:D}'",
        Enum e => _enumStorage == EnumStorage.AsString
            ? $"'{e}'"
            : Convert.ToInt64(e).ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => $"'{val}'"
    };
}
