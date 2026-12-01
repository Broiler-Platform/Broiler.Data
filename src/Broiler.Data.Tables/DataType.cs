namespace Broiler.Data.Tables;

/// <summary>
/// Supported primitive data types for table columns.
/// </summary>
public enum DataType : byte
{
    /// <summary>
    /// 64-bit signed integer (System.Int64).
    /// </summary>
    Integer = 1,

    /// <summary>
    /// 64-bit double-precision floating point (System.Double).
    /// </summary>
    Real = 2,

    /// <summary>
    /// UTF-8 encoded text string (System.String).
    /// </summary>
    Text = 3,

    /// <summary>
    /// Binary byte array (System.Byte[]).
    /// </summary>
    Blob = 4,

    /// <summary>
    /// 1-byte boolean (System.Boolean).
    /// </summary>
    Boolean = 5
}
