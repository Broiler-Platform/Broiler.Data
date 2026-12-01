namespace Broiler.Data.Tables;

internal static class SchemaValidator
{
    public static Record ValidateAndClone(Record record, TableSchema schema)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (record.Values.Length != schema.Columns.Count)
        {
            throw new ArgumentException(
                $"Record has {record.Values.Length} values, but table '{schema.TableName}' requires {schema.Columns.Count} columns.",
                nameof(record));
        }

        object?[] clonedValues = new object?[schema.Columns.Count];

        for (int i = 0; i < schema.Columns.Count; i++)
        {
            ColumnDefinition col = schema.Columns[i];
            object? val = record.Values[i];

            if (val is null)
            {
                if (!col.IsNullable)
                {
                    throw new ArgumentException(
                        $"Column '{col.Name}' in table '{schema.TableName}' is not nullable and cannot be null.",
                        nameof(record));
                }
                clonedValues[i] = null;
                continue;
            }

            switch (col.DataType)
            {
                case DataType.Integer:
                    if (val is long l)
                    {
                        clonedValues[i] = l;
                    }
                    else if (val is int or short or byte or sbyte or uint or ushort)
                    {
                        clonedValues[i] = Convert.ToInt64(val);
                    }
                    else
                    {
                        throw new ArgumentException(
                            $"Column '{col.Name}' in table '{schema.TableName}' expects Integer (Int64), got {val.GetType().Name}.",
                            nameof(record));
                    }
                    break;

                case DataType.Real:
                    if (val is double d)
                    {
                        clonedValues[i] = d;
                    }
                    else if (val is float f)
                    {
                        clonedValues[i] = (double)f;
                    }
                    else if (val is long longVal)
                    {
                        clonedValues[i] = (double)longVal;
                    }
                    else if (val is int intVal)
                    {
                        clonedValues[i] = (double)intVal;
                    }
                    else
                    {
                        throw new ArgumentException(
                            $"Column '{col.Name}' in table '{schema.TableName}' expects Real (Double), got {val.GetType().Name}.",
                            nameof(record));
                    }
                    break;

                case DataType.Text:
                    if (val is string s)
                    {
                        clonedValues[i] = s;
                    }
                    else
                    {
                        throw new ArgumentException(
                            $"Column '{col.Name}' in table '{schema.TableName}' expects Text (String), got {val.GetType().Name}.",
                            nameof(record));
                    }
                    break;

                case DataType.Blob:
                    if (val is byte[] blob)
                    {
                        // Defensive clone for byte array
                        clonedValues[i] = (byte[])blob.Clone();
                    }
                    else
                    {
                        throw new ArgumentException(
                            $"Column '{col.Name}' in table '{schema.TableName}' expects Blob (byte[]), got {val.GetType().Name}.",
                            nameof(record));
                    }
                    break;

                case DataType.Boolean:
                    if (val is bool b)
                    {
                        clonedValues[i] = b;
                    }
                    else
                    {
                        throw new ArgumentException(
                            $"Column '{col.Name}' in table '{schema.TableName}' expects Boolean, got {val.GetType().Name}.",
                            nameof(record));
                    }
                    break;

                default:
                    throw new InvalidOperationException($"Unsupported data type {col.DataType}.");
            }
        }

        return new Record(record.Id, clonedValues);
    }
}
