using Microsoft.Data.Sqlite;

namespace Settings;

public sealed record Catalog(string DatabaseId, IReadOnlyDictionary<string, long> Versions);

public sealed class SettingsStore(string file)
{
    private readonly string connection = new SqliteConnectionStringBuilder
    {
        DataSource = file,
        DefaultTimeout = 3
    }.ToString();

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connection);
        db.Open();
        return db;
    }

    public Catalog Initialize()
    {
        using var db = Open();
        using var schema = db.CreateCommand();
        schema.CommandText = "PRAGMA journal_mode = WAL";
        schema.ExecuteNonQuery();
        schema.CommandText = """
            CREATE TABLE IF NOT EXISTS metadata (
                singleton INTEGER PRIMARY KEY CHECK (singleton = 1), id TEXT NOT NULL);
            INSERT OR IGNORE INTO metadata VALUES (1, lower(hex(randomblob(16))));
            CREATE TABLE IF NOT EXISTS settings (
                name TEXT PRIMARY KEY,
                value INTEGER NOT NULL,
                version INTEGER NOT NULL CHECK (version > 0));
            SELECT id FROM metadata WHERE singleton = 1;
            """;
        string id = (string)schema.ExecuteScalar()!;
        var versions = new Dictionary<string, long>();
        foreach (var rule in Rule.All)
        {
            using var seed = db.CreateCommand();
            seed.CommandText = """
                INSERT OR IGNORE INTO settings VALUES ($name, $initial, 1);
                SELECT version FROM settings WHERE name = $name;
                """;
            seed.Parameters.AddWithValue("$name", rule.Name);
            seed.Parameters.AddWithValue("$initial", rule.Initial);
            versions[rule.Name] = (long)seed.ExecuteScalar()!;
        }
        return new Catalog(id, versions);
    }

    public SettingValue Read(Rule rule)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT value, version FROM settings WHERE name = $name";
        command.Parameters.AddWithValue("$name", rule.Name);
        using var row = command.ExecuteReader();
        if (!row.Read() || !rule.Accepts(row.GetInt32(0)))
            throw new InvalidDataException($"Missing or invalid setting {rule.Name}.");
        return new SettingValue(rule.Name, row.GetInt32(0), row.GetInt64(1));
    }

    public SettingValue? CompareAndSet(string name, long expected, int value)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            UPDATE settings SET value = $value, version = version + 1
            WHERE name = $name AND version = $expected
            RETURNING version;
            """;
        command.Parameters.AddWithValue("$value", value);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$expected", expected);
        return command.ExecuteScalar() is long version ? new(name, value, version) : null;
    }
}
