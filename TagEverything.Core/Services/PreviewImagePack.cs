using System.Text;

namespace TagEverything.Core.Services;

public sealed record PreviewImage(ReadOnlyMemory<byte> Data, double? TimeSeconds = null);

// A separate BLOB keeps preview galleries out of catalog queries and preserves them
// in database backups and the existing journal/recycle snapshots.
public static class PreviewImagePack
{
    private const uint Magic = 0x31504554; // TEP1
    public static byte[]? Encode(IReadOnlyList<PreviewImage> images)
    {
        if (images.Count == 0) return null;
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output, Encoding.UTF8, true);
        writer.Write(Magic); writer.Write(images.Count);
        foreach (var image in images)
        {
            if (image.Data.IsEmpty) throw new ArgumentException("预览图不能为空。", nameof(images));
            writer.Write(image.TimeSeconds ?? double.NaN);
            writer.Write(image.Data.Length); writer.Write(image.Data.Span);
        }
        return output.ToArray();
    }

    public static IReadOnlyList<PreviewImage> Decode(byte[]? data)
    {
        if (data == null || data.Length == 0) return [];
        using var input = new MemoryStream(data, false);
        using var reader = new BinaryReader(input);
        if (input.Length < 8 || reader.ReadUInt32() != Magic) throw new InvalidDataException("预览图数据格式无效。");
        var count = reader.ReadInt32();
        if (count <= 0 || count > (input.Length - input.Position) / 13) throw new InvalidDataException("预览图数量无效。");
        var images = new List<PreviewImage>(count);
        for (var i = 0; i < count; i++)
        {
            if (input.Length - input.Position < 12) throw new InvalidDataException("预览图数据不完整。");
            var time = reader.ReadDouble(); var length = reader.ReadInt32();
            if ((!double.IsNaN(time) && (!double.IsFinite(time) || time < 0)) || length <= 0 || length > input.Length - input.Position)
                throw new InvalidDataException("预览图数据无效。");
            images.Add(new(data.AsMemory((int)input.Position, length), double.IsNaN(time) ? null : time));
            input.Position += length;
        }
        if (input.Position != input.Length) throw new InvalidDataException("预览图数据包含无效内容。");
        return images;
    }
}
