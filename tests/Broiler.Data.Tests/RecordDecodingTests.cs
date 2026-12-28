namespace Broiler.Data.Tests;

using Broiler.Data.Tables;
using Xunit;
using Record = Broiler.Data.Tables.Record;

public sealed class RecordDecodingTests
{
    private static readonly TableSchema Schema = new("T",
    [
        new ColumnDefinition("I", DataType.Integer), new ColumnDefinition("R", DataType.Real),
        new ColumnDefinition("S", DataType.Text), new ColumnDefinition("N", DataType.Text, isNullable: true),
        new ColumnDefinition("X", DataType.Blob), new ColumnDefinition("B", DataType.Boolean)
    ]);

    private static readonly object?[] Values = [42L, 1.5, "h\u00e9llo", null, new byte[] { 1, 2, 3 }, true];

    [Fact]
    public void EveryDecoderAgrees()
    {
        byte[] payload = RecordSerializer.Serialize(new Record(1, Values), Schema);

        Assert.Equal(Values, RecordSerializer.Deserialize(payload, 1, Schema).Values);
        Assert.Equal([true, null, 42L], RecordSerializer.DeserializeProjected(payload, 1, Schema, [5, 3, 0]).Values);
        for (int i = 0; i < Values.Length; i++)
            Assert.Equal(Values[i], RecordPayloadReader.ReadValue(payload, Schema, i));
        Assert.Equal(42L, RecordPayloadReader.ReadInt64(payload, Schema, 0));
        Assert.Equal(1.5, RecordPayloadReader.ReadDouble(payload, Schema, 1));
        Assert.Equal("h\u00e9llo", RecordPayloadReader.ReadString(payload, Schema, 2));
        Assert.Equal(new byte[] { 1, 2, 3 }, RecordPayloadReader.ReadBlob(payload, Schema, 4));
        Assert.True(RecordPayloadReader.ReadBoolean(payload, Schema, 5));
        Assert.Throws<InvalidCastException>(() => RecordPayloadReader.ReadString(payload, Schema, 3));
    }

    [Fact]
    public void EveryTruncatedPayloadIsRejectedByEveryDecoder()
    {
        byte[] payload = RecordSerializer.Serialize(new Record(1, Values), Schema);
        for (int length = 0; length < payload.Length; length++)
        {
            byte[] truncated = payload[..length];
            Assert.Throws<InvalidDataException>(() => RecordSerializer.Deserialize(truncated, 1, Schema));
            Assert.Throws<InvalidDataException>(() => RecordSerializer.DeserializeProjected(truncated, 1, Schema, [0]));
            Assert.Throws<InvalidDataException>(() =>
            {
                RecordPayloadReader.ValidateHeader(truncated, Schema);
                RecordPayloadReader.ReadValue(truncated, Schema, 5);
            });
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public void InvalidFieldLengthIsRejected(int length)
    {
        byte[] payload = RecordSerializer.Serialize(new Record(1, Values), Schema);
        BitConverter.TryWriteBytes(payload.AsSpan(4 + 1 + 8 + 8), length);

        Assert.Throws<InvalidDataException>(() => RecordSerializer.Deserialize(payload, 1, Schema));
        Assert.Throws<InvalidDataException>(() => RecordPayloadReader.ReadString(payload, Schema, 2));
        Assert.Throws<InvalidDataException>(() => RecordPayloadReader.ReadBoolean(payload, Schema, 5));
    }
}
