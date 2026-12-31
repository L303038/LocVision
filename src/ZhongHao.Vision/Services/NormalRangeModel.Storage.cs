using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ZhongHao.Vision.Services;

internal sealed partial class NormalRangeModel
{
    private const int FormatVersion = 1;
    private static readonly byte[] Magic = "LVGR"u8.ToArray();

    internal void Write(string file, string settings)
    {
        byte[] metadata = Encoding.UTF8.GetBytes(settings);
        if (metadata.Length > 8192) throw new InvalidDataException("良品模型参数长度超限。");
        using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(output, Encoding.UTF8, true);
        writer.Write(Magic);
        writer.Write(FormatVersion);
        writer.Write(Anchor.Width);
        writer.Write(Anchor.Height);
        writer.Write(Count);
        writer.Write(metadata.Length);
        writer.Write(metadata);
        writer.Write(Anchor.Pixels);
        writer.Write(Low.Pixels);
        writer.Write(High.Pixels);
        writer.Write(Checksum(Anchor, Low, High, Count, metadata));
    }

    internal static (NormalRangeModel Model, string Settings) Read(string file)
    {
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(input, Encoding.UTF8, true);
        if (!reader.ReadBytes(4).SequenceEqual(Magic) || reader.ReadInt32() != FormatVersion)
            throw new InvalidDataException("良品模型格式不匹配，请用原始良品图重新学习。");
        int width = reader.ReadInt32(), height = reader.ReadInt32();
        int length = ValidateSize(width, height);
        int count = reader.ReadInt32(), size = reader.ReadInt32();
        if (count < 3 || size is < 1 or > 8192 || input.Length != 24L + size + length * 3L + 32)
            throw new InvalidDataException("良品模型数据不完整，请重新学习或导入。");
        var metadata = reader.ReadBytes(size);
        Gray Load() => new(width, height, reader.ReadBytes(length));
        var anchor = Load();
        var low = Load();
        var high = Load();
        if (!Checksum(anchor, low, high, count, metadata).SequenceEqual(reader.ReadBytes(32)))
            throw new InvalidDataException("良品模型校验失败，不能用于检测。请重新学习或导入。");
        return (new NormalRangeModel(anchor, low, high, count), Encoding.UTF8.GetString(metadata));
    }

    private static byte[] Checksum(Gray anchor, Gray low, Gray high, int count, byte[] metadata)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(BitConverter.GetBytes(anchor.Width));
        hash.AppendData(BitConverter.GetBytes(anchor.Height));
        hash.AppendData(BitConverter.GetBytes(count));
        hash.AppendData(metadata);
        hash.AppendData(anchor.Pixels);
        hash.AppendData(low.Pixels);
        hash.AppendData(high.Pixels);
        return hash.GetHashAndReset();
    }
}
