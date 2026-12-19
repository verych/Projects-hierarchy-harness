using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Harness.Storage;

/// <summary>Tiny helpers for parameterized SQL. No ORM, no generic repository.</summary>
internal static class Db
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static int Exec(this SqliteConnection c, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = Command(c, tx, sql, args);
        return cmd.ExecuteNonQuery();
    }

    public static object? Scalar(this SqliteConnection c, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = Command(c, tx, sql, args);
        return cmd.ExecuteScalar();
    }

    public static List<T> Query<T>(this SqliteConnection c, SqliteTransaction? tx, string sql, Func<SqliteDataReader, T> map,
        params (string Name, object? Value)[] args)
    {
        using var cmd = Command(c, tx, sql, args);
        using var reader = cmd.ExecuteReader();
        var list = new List<T>();
        while (reader.Read())
            list.Add(map(reader));
        return list;
    }

    public static T? QuerySingle<T>(this SqliteConnection c, SqliteTransaction? tx, string sql, Func<SqliteDataReader, T> map,
        params (string Name, object? Value)[] args) where T : class =>
        c.Query(tx, sql, map, args).FirstOrDefault();

    private static SqliteCommand Command(SqliteConnection c, SqliteTransaction? tx, string sql, (string Name, object? Value)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, ToDb(value));
        return cmd;
    }

    private static object ToDb(object? value) => value switch
    {
        null => DBNull.Value,
        Guid g => g.ToString(),
        DateTime d => Time(d),
        bool b => b ? 1 : 0,
        Enum e => e.ToString(),
        _ => value,
    };

    public static string Time(DateTime d) =>
        DateTime.SpecifyKind(d, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

    public static string ToJson<T>(T value) => JsonSerializer.Serialize(value, Json);

    public static T FromJson<T>(string json) where T : new() =>
        string.IsNullOrEmpty(json) ? new T() : JsonSerializer.Deserialize<T>(json, Json) ?? new T();

    // Reader helpers by column name keep mapping code readable.
    public static Guid G(this SqliteDataReader r, string col) => Guid.Parse(r.GetString(r.GetOrdinal(col)));

    public static Guid? GN(this SqliteDataReader r, string col)
    {
        var i = r.GetOrdinal(col);
        return r.IsDBNull(i) ? null : Guid.Parse(r.GetString(i));
    }

    public static string S(this SqliteDataReader r, string col) => r.GetString(r.GetOrdinal(col));

    public static string? SN(this SqliteDataReader r, string col)
    {
        var i = r.GetOrdinal(col);
        return r.IsDBNull(i) ? null : r.GetString(i);
    }

    public static long L(this SqliteDataReader r, string col) => r.GetInt64(r.GetOrdinal(col));
    public static int I(this SqliteDataReader r, string col) => r.GetInt32(r.GetOrdinal(col));
    public static double D(this SqliteDataReader r, string col) => r.GetDouble(r.GetOrdinal(col));
    public static bool B(this SqliteDataReader r, string col) => r.GetInt64(r.GetOrdinal(col)) != 0;

    public static DateTime T(this SqliteDataReader r, string col) =>
        DateTime.Parse(r.GetString(r.GetOrdinal(col)), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    public static DateTime? TN(this SqliteDataReader r, string col)
    {
        var s = r.SN(col);
        return s is null ? null : DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
    }

    public static TEnum E<TEnum>(this SqliteDataReader r, string col) where TEnum : struct, Enum =>
        Enum.Parse<TEnum>(r.S(col));

    public static TEnum? EN<TEnum>(this SqliteDataReader r, string col) where TEnum : struct, Enum
    {
        var s = r.SN(col);
        return s is null ? null : Enum.Parse<TEnum>(s);
    }
}
