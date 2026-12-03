using System.Text;
using System.Text.Json;

using ShadowBackup.Format;

namespace ShadowBackup.Tests;

/// <summary>
/// The descriptive properties M2 adds within format v1 (docs/format.md §10, §11, §15): <c>securityDescriptor</c> and
/// <c>streams</c> on nodes, <c>ownerSid</c> and <c>shadowCopy</c> on snapshots. Tree bytes are hashed into Blob IDs, so
/// their encoding is checked byte for byte against the documented order.
/// </summary>
public sealed class NodeEncodingTests
{
    private static readonly BlobId Descriptor = BlobId.Parse(new string('d', 64));
    private static readonly BlobId Chunk = BlobId.Parse(new string('c', 64));
    private static readonly BlobId StreamChunk = BlobId.Parse(new string('5', 64));
    private static readonly BlobId Subtree = BlobId.Parse(new string('e', 64));
    private static readonly DateTimeOffset Time = new(2026, 1, 15, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_file_node_writes_securityDescriptor_after_fileId_then_streams_then_content()
    {
        var node = new TreeNode("a.txt", NodeType.File)
        {
            Size = 5,
            Btime = Time,
            Mtime = Time,
            Ctime = Time,
            Attributes = 32,
            FileId = "0x0000000000000001",
            SecurityDescriptor = Descriptor,
            Streams = [new NodeStream("Zone.Identifier", [StreamChunk])],
            Content = [Chunk],
        };

        var json = Encoding.UTF8.GetString(TreeCodec.Encode([node]));

        Assert.Equal(
            Json("{'nodes':[{'name':'a.txt','type':'file','size':5,'btime':'2026-01-15T09:00:00+00:00','mtime':'2026-01-15T09:00:00+00:00',"
                + "'ctime':'2026-01-15T09:00:00+00:00','attributes':32,'fileId':'0x0000000000000001',"
                + $"'securityDescriptor':'{Descriptor}','streams':[{{'name':'Zone.Identifier','content':['{StreamChunk}']}}],'content':['{Chunk}']}}]}}"),
            json);
    }

    [Fact]
    public void A_dir_node_writes_securityDescriptor_after_attributes_then_streams_then_subtree()
    {
        var node = new TreeNode("src", NodeType.Dir)
        {
            Btime = Time,
            Mtime = Time,
            Attributes = 16,
            SecurityDescriptor = Descriptor,
            Streams = [new NodeStream("tag", [])],
            Subtree = Subtree,
        };

        var json = Encoding.UTF8.GetString(TreeCodec.Encode([node]));

        Assert.Equal(
            Json("{'nodes':[{'name':'src','type':'dir','btime':'2026-01-15T09:00:00+00:00','mtime':'2026-01-15T09:00:00+00:00','attributes':16,"
                + $"'securityDescriptor':'{Descriptor}','streams':[{{'name':'tag','content':[]}}],'subtree':'{Subtree}'}}]}}"),
            json);
    }

    [Fact]
    public void Nodes_with_the_new_properties_decode_as_known_metadata_and_encode_to_the_same_bytes()
    {
        var stored = Encoding.UTF8.GetBytes(
            $$"""{"nodes":[{"name":"a.txt","type":"file","size":0,"btime":"2026-01-15T09:00:00+00:00","mtime":"2026-01-15T09:00:00+00:00","attributes":32,"securityDescriptor":"{{Descriptor}}","streams":[{"name":"Zone.Identifier","content":["{{StreamChunk}}"]}],"content":[]}]}""");

        var node = Assert.Single(TreeCodec.Decode(Subtree, stored));

        Assert.Null(node.UnknownProperties);
        Assert.Equal(Descriptor, node.SecurityDescriptor);
        var stream = Assert.Single(node.Streams!);
        Assert.Equal("Zone.Identifier", stream.Name);
        Assert.Equal([StreamChunk], stream.Content);
        Assert.Equal(stored, TreeCodec.Encode([node]));
    }

    [Fact]
    public void Streams_are_written_in_ordinal_order_of_their_names()
    {
        var node = new TreeNode("a.txt", NodeType.File)
        {
            Size = 0,
            Btime = Time,
            Mtime = Time,
            Attributes = 32,
            Streams = [new NodeStream("b", []), new NodeStream("Zone.Identifier", []), new NodeStream("a", [])],
            Content = [],
        };

        var json = Encoding.UTF8.GetString(TreeCodec.Encode([node]));

        Assert.Contains(Json("'streams':[{'name':'Zone.Identifier','content':[]},{'name':'a','content':[]},{'name':'b','content':[]}]"), json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"name":"","content":[]}""")]
    [InlineData("""{"name":"a:b","content":[]}""")]
    [InlineData("""{"name":"x"}""")]
    public void A_stream_without_a_valid_name_or_content_is_corrupt(string stream)
    {
        var stored = Encoding.UTF8.GetBytes(
            $$"""{"nodes":[{"name":"a.txt","type":"file","size":0,"btime":"2026-01-15T09:00:00+00:00","mtime":"2026-01-15T09:00:00+00:00","attributes":32,"streams":[{{stream}}],"content":[]}]}""");

        var error = Assert.Throws<RepositoryException>(() => TreeCodec.Decode(Subtree, stored));

        Assert.Equal(RepositoryError.Corrupt, error.Error);
    }

    [Fact]
    public void A_snapshot_writes_ownerSid_and_shadowCopy_only_when_set()
    {
        var snapshot = new SnapshotDocument(Time, Subtree, null, "HOST", [@"C:\a"], [], "succeeded", new SnapshotSummary(0, 0, 0, 0, 0, 0), "ShadowBackup/0.1.0");

        var without = JsonSerializer.Serialize(snapshot, FormatJson.Default.SnapshotDocument);
        var with = JsonSerializer.Serialize(snapshot with { OwnerSid = "S-1-5-21-1-2-3-1001", ShadowCopy = true }, FormatJson.Default.SnapshotDocument);
        var read = FormatJson.Parse(Encoding.UTF8.GetBytes(with), FormatJson.Default.SnapshotDocument);

        Assert.DoesNotContain("ownerSid", without, StringComparison.Ordinal);
        Assert.DoesNotContain("shadowCopy", without, StringComparison.Ordinal);
        Assert.EndsWith(""","ownerSid":"S-1-5-21-1-2-3-1001","shadowCopy":true}""", with, StringComparison.Ordinal);
        Assert.Equal("S-1-5-21-1-2-3-1001", read.OwnerSid);
        Assert.True(read.ShadowCopy);
    }

    /// <summary>JSON written with single quotes, for readable expected values.</summary>
    private static string Json(string singleQuoted) => singleQuoted.Replace('\'', '"');
}
