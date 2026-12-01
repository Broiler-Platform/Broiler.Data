namespace Broiler.Data.Query;

/// <summary>
/// Comparison operators supported in query filter predicates.
/// </summary>
public enum ComparisonOperator
{
    /// <summary>
    /// Equal (==).
    /// </summary>
    Equal,

    /// <summary>
    /// Not equal (!=).
    /// </summary>
    NotEqual,

    /// <summary>
    /// Less than (&lt;).
    /// </summary>
    LessThan,

    /// <summary>
    /// Less than or equal (&lt;=).
    /// </summary>
    LessThanOrEqual,

    /// <summary>
    /// Greater than (&gt;).
    /// </summary>
    GreaterThan,

    /// <summary>
    /// Greater than or equal (&gt;=).
    /// </summary>
    GreaterThanOrEqual
}
