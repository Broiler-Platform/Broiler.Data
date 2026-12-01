namespace Broiler.Data.AdoNet;

using System.Data.Common;

/// <summary>
/// Represents a set of methods for creating instances of a Broiler.Data provider's implementation of the data source classes.
/// </summary>
public sealed class BroilerFactory : DbProviderFactory
{
    /// <summary>
    /// Gets the singleton instance of the <see cref="BroilerFactory"/>.
    /// </summary>
    public static readonly BroilerFactory Instance = new();

    private BroilerFactory()
    {
    }

    /// <inheritdoc />
    public override DbCommand CreateCommand() => new BroilerCommand();

    /// <inheritdoc />
    public override DbConnection CreateConnection() => new BroilerConnection();

    /// <inheritdoc />
    public override DbConnectionStringBuilder CreateConnectionStringBuilder() => new BroilerConnectionStringBuilder();

    /// <inheritdoc />
    public override DbParameter CreateParameter() => new BroilerParameter();
}
