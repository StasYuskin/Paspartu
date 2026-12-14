using System.Buffers.Binary;

namespace FrameTV.Sources;

public static class ImageLimits
{
    private const int MaximumSide = 4096;
    private const long MaximumPixels = 8_388_608;

    public static void Validate(ReadOnlySpan<byte> data, string extension)
    {
        (int width, int height) = extension.ToLowerInvariant() switch
        {
            ".png" => PngSize(data),
            ".jpg" or ".jpeg" => JpegSize(data),
            _ => throw new InvalidDataException("Unsupported image format"),
        };
        if (width <= 0 || height <= 0 || width > MaximumSide || height > MaximumSide ||
            (long)width * height > MaximumPixels)
            throw new InvalidDataException("Image dimensions exceed the configured limit");
    }

    private static (int, int) PngSize(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> signature = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
        if (data.Length < 33 || !data[..8].SequenceEqual(signature) ||
            BinaryPrimitives.ReadInt32BigEndian(data.Slice(8, 4)) != 13 ||
            !data.Slice(12, 4).SequenceEqual(new byte[] { 73, 72, 68, 82 }))
            throw new InvalidDataException("Invalid PNG header");
        if (data[24] != 8 || data[25] is not (0 or 2 or 3 or 4 or 6) ||
            data[26] != 0 || data[27] != 0 || data[28] > 1)
            throw new InvalidDataException("PNG must use supported 8-bit color");
        bool pixels = false;
        int offset = 8;
        while (offset <= data.Length - 12)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
            if (length > (uint)(data.Length - offset - 12)) break;
            uint type = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset + 4, 4));
            if (type == 0x6163544c) throw new InvalidDataException("Animated PNG is not supported");
            if (type == 0x49444154) pixels = true;
            offset += checked((int)length + 12);
            if (type == 0x49454e44)
            {
                if (length != 0 || !pixels || offset != data.Length) break;
                return (BinaryPrimitives.ReadInt32BigEndian(data.Slice(16, 4)),
                    BinaryPrimitives.ReadInt32BigEndian(data.Slice(20, 4)));
            }
        }
        throw new InvalidDataException("PNG is truncated or missing image data");
    }

    private static (int, int) JpegSize(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xff || data[1] != 0xd8)
            throw new InvalidDataException("Invalid JPEG header");
        int offset = 2;
        while (offset + 4 <= data.Length)
        {
            if (data[offset++] != 0xff) throw new InvalidDataException("Invalid JPEG segment");
            while (offset < data.Length && data[offset] == 0xff) offset++;
            if (offset >= data.Length) break;
            byte marker = data[offset++];
            if (marker is 0xd9 or 0xda) break;
            if (marker is 0x01 or (>= 0xd0 and <= 0xd7)) continue;
            if (offset + 2 > data.Length) break;
            int length = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
            if (length < 2 || offset + length > data.Length) break;
            bool frame = marker is >= 0xc0 and <= 0xcf && marker is not (0xc4 or 0xc8 or 0xcc);
            if (frame)
            {
                if (length < 8 || data[offset + 2] != 8 || data[offset + 7] is not (1 or 3) ||
                    length != 8 + 3 * data[offset + 7])
                    throw new InvalidDataException("JPEG must use supported 8-bit grayscale or RGB color");
                return (BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 5, 2)),
                    BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 3, 2)));
            }
            offset += length;
        }
        throw new InvalidDataException("JPEG dimensions missing");
    }
}
