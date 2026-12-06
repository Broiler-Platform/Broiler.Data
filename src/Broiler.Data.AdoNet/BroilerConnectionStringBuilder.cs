namespace Broiler.Data.AdoNet;

using System.Data.Common;

/// <summary>
/// Provides a simple connection string builder for Broiler.Data ADO.NET connections.
/// </summary>
public sealed class BroilerConnectionStringBuilder : DbConnectionStringBuilder
{
    public const string DataSourceKey = "Data Source";
    public const string JournalKey = "Journal";
    public const string LargeJournalKey = "Large Journal";
    private const string AltDataSourceKey = "DataSource";
    private const string FilenameKey = "Filename";

    /// <summary>
    /// Gets or sets the path to the database file, or <c>:memory:</c> for an in-memory database.
    /// </summary>
    public string DataSource
    {
        get
        {
            if (TryGetValue(DataSourceKey, out object? val) && val is string s && !string.IsNullOrWhiteSpace(s))
            {
                return s;
            }

            if (TryGetValue(AltDataSourceKey, out val) && val is string s2 && !string.IsNullOrWhiteSpace(s2))
            {
                return s2;
            }

            if (TryGetValue(FilenameKey, out val) && val is string s3 && !string.IsNullOrWhiteSpace(s3))
            {
                return s3;
            }

            return ":memory:";
        }
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                this[DataSourceKey] = ":memory:";
            }
            else
            {
                this[DataSourceKey] = value;
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether this connection string specifies an in-memory database.
    /// </summary>
    public bool IsMemory => string.Equals(DataSource, ":memory:", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Enables the PREVIEW journal for a file-backed database. Existing journal databases
    /// are automatically recognized, and continue journaling regardless of this setting.
    /// </summary>
    public bool UseJournal
    {
        get => TryGetValue(JournalKey, out object? value) && Convert.ToBoolean(value, System.Globalization.CultureInfo.InvariantCulture);
        set => this[JournalKey] = value;
    }

    /// <summary>Enables the preview 16 GiB journal format when creating a journal. Existing journals retain their format.</summary>
    public bool UseLargeJournal
    {
        get => TryGetValue(LargeJournalKey, out object? value) && Convert.ToBoolean(value, System.Globalization.CultureInfo.InvariantCulture);
        set => this[LargeJournalKey] = value;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BroilerConnectionStringBuilder"/> class.
    /// </summary>
    public BroilerConnectionStringBuilder()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BroilerConnectionStringBuilder"/> class with an initial connection string.
    /// </summary>
    /// <param name="connectionString">The connection string to parse.</param>
    public BroilerConnectionStringBuilder(string? connectionString)
    {
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            ConnectionString = connectionString;
        }
    }
}
