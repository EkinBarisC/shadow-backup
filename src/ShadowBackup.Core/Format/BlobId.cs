using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShadowBackup.Format;

/// <summary>A Blob ID: HMAC-SHA256(MacKey, plaintext), written as 64 lowercase hex characters (docs/format.md §7).</summary>
[JsonConverter(typeof(BlobIdJsonConverter))]
internal readonly record struct BlobId
{
    public const int Size = 32;

    private BlobId(string hex) => Hex = hex;

    public string Hex { get; }

    public static BlobId Compute(ReadOnlySpan<byte> macKey, ReadOnlySpan<byte> plaintext) =>
        new(Convert.ToHexStringLower(HMACSHA256.HashData(macKey, plaintext)));

    public static BlobId FromBytes(ReadOnlySpan<byte> bytes) =>
        bytes.Length == Size ? new(Convert.ToHexStringLower(bytes)) : throw new FormatException("A Blob ID is 32 bytes.");

    public static BlobId Parse(string hex) =>
        hex is { Length: Size * 2 } && hex.All(char.IsAsciiHexDigitLower) ? new(hex) : throw new FormatException($"'{hex}' is not a Blob ID.");

    public void WriteBytes(Span<byte> destination) => Convert.FromHexString(Hex, destination, out _, out _);

    public override string ToString() => Hex;
}

internal sealed class BlobIdJsonConverter : JsonConverter<BlobId>
{
    public override BlobId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        try
        {
            return BlobId.Parse(reader.GetString() ?? throw new JsonException("A Blob ID must be a string."));
        }
        catch (FormatException ex)
        {
            throw new JsonException(ex.Message, ex);
        }
    }

    public override void Write(Utf8JsonWriter writer, BlobId value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.Hex);
    }
}

/// <summary>The two kinds of blob. A pack holds blobs of one kind only (docs/format.md §8).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BlobType>))]
internal enum BlobType : byte
{
    [JsonStringEnumMemberName("data")]
    Data = 0,

    [JsonStringEnumMemberName("tree")]
    Tree = 1,
}
