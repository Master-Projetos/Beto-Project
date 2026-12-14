using System.Buffers.Binary;
using System.Text;
using ListaMateriais.Kmz;

namespace ListaMateriais.Poles;

/// <summary>Kinds of field of an Esri file geodatabase table.</summary>
internal enum GdbFieldType : byte
{
    Int16 = 0, Int32 = 1, Float32 = 2, Float64 = 3, String = 4, Date = 5, ObjectId = 6, Geometry = 7, Binary = 8,
    Raster = 9, Guid = 10, GlobalId = 11, Xml = 12, Int64 = 13, DateOnly = 14, TimeOnly = 15, DateTimeOffset = 16,
}

/// <param name="XOrigin">For geometry fields: coordinates are stored as integers, from this origin...</param>
/// <param name="Scale">...times this scale.</param>
internal sealed record GdbField(string Name, GdbFieldType Type, bool Nullable, double XOrigin = 0, double YOrigin = 0, double Scale = 1);

/// <summary>
/// Reads the rows of one table (.gdbtable) of an Esri file geodatabase, the format ANEEL publishes the
/// BDGD in, from start to end without seeking: the table may come straight out of a download. Only what
/// the poles need is read: numbers, texts, points and the outer shape of polygons. Follows the format as
/// documented by the GDAL project (OpenFileGDB).
/// </summary>
internal sealed class GdbTableReader
{
    private readonly Stream _stream;
    private readonly int _nullBytes;
    private int _left;

    public IReadOnlyList<GdbField> Fields { get; }

    /// <summary>Rows the table says it has; the reader stops there.</summary>
    public int RowCount { get; }

    public GdbTableReader(Stream stream)
    {
        _stream = stream;
        var header = ReadExactly(40);
        RowCount = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        _left = RowCount;
        var fieldsAt = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(32));
        if (fieldsAt < 40 || fieldsAt > 1 << 20)
            throw new InvalidDataException("Tabela de geodatabase com cabeçalho inesperado.");
        ReadExactly((int)(fieldsAt - 40));
        var size = BinaryPrimitives.ReadInt32LittleEndian(ReadExactly(4));
        if (size < 10 || size > 10 << 20)
            throw new InvalidDataException("Tabela de geodatabase com a lista de campos inesperada.");
        Fields = ParseFields(ReadExactly(size));
        _nullBytes = (Fields.Count(f => f.Nullable) + 7) / 8;
    }

    private static List<GdbField> ParseFields(byte[] b)
    {
        // version (4), flags (4), field count (2), then the fields.
        var count = BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(8));
        var p = 10;
        var fields = new List<GdbField>(count);
        for (var i = 0; i < count; i++)
        {
            var name = Utf16(b, ref p);
            Utf16(b, ref p); // alias
            var type = (GdbFieldType)b[p++];
            switch (type)
            {
                case GdbFieldType.String:
                {
                    p += 4; // width
                    var flags = b[p++];
                    var defaultLength = (int)VarUInt(b, ref p);
                    p += defaultLength;
                    fields.Add(new GdbField(name, type, (flags & 1) != 0));
                    break;
                }
                case GdbFieldType.ObjectId:
                    p += 2;
                    fields.Add(new GdbField(name, type, false));
                    break;
                case GdbFieldType.Geometry:
                {
                    p++; // unknown
                    var flags = b[p++];
                    var wktLength = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p));
                    p += 2 + wktLength;
                    var extra = b[p++];
                    var (hasM, hasZ) = ((extra & 2) != 0, (extra & 4) != 0);
                    var xOrigin = Double(b, ref p);
                    var yOrigin = Double(b, ref p);
                    var scale = Double(b, ref p);
                    if (hasM)
                        p += 16;
                    if (hasZ)
                        p += 16;
                    p += 8; // xy tolerance
                    if (hasM)
                        p += 8;
                    if (hasZ)
                        p += 8;
                    p += 32; // extent
                    // Then, depending on the version, Z and M extents: what comes before the sizes of the spatial
                    // grid is skipped 8 bytes at a time, as GDAL does.
                    while (!(b[p] == 0 && b[p + 1] is >= 1 and <= 3 && b[p + 2] == 0 && b[p + 3] == 0 && b[p + 4] == 0))
                        p += 8;
                    var grids = b[p + 1];
                    p += 5 + 8 * grids;
                    fields.Add(new GdbField(name, type, (flags & 1) != 0, xOrigin, yOrigin, scale));
                    break;
                }
                case GdbFieldType.Binary or GdbFieldType.Guid or GdbFieldType.GlobalId or GdbFieldType.Xml:
                {
                    p++;
                    var flags = b[p++];
                    fields.Add(new GdbField(name, type, (flags & 1) != 0));
                    break;
                }
                case GdbFieldType.Raster:
                    throw new InvalidDataException("Tabelas com imagens não são lidas.");
                default:
                {
                    p++; // width
                    var flags = b[p++];
                    var defaultLength = b[p++];
                    p += defaultLength;
                    fields.Add(new GdbField(name, type, (flags & 1) != 0));
                    break;
                }
            }
        }
        return fields;
    }

    /// <summary>The next row, by field name; null when there are no more. Texts are strings, numbers doubles, geometry the raw bytes.</summary>
    public Dictionary<string, object?>? Next()
    {
        while (_left > 0)
        {
            var sizeBytes = new byte[4];
            if (_stream.ReadAtLeast(sizeBytes, 4, throwOnEndOfStream: false) < 4)
                return null;
            var size = BinaryPrimitives.ReadInt32LittleEndian(sizeBytes);
            if (size < 0)
            {
                // A deleted row: its space is skipped.
                ReadExactly(-size);
                continue;
            }
            _left--;
            return Parse(ReadExactly(size));
        }
        return null;
    }

    private Dictionary<string, object?> Parse(byte[] r)
    {
        var row = new Dictionary<string, object?>(Fields.Count, StringComparer.Ordinal);
        var p = _nullBytes;
        var bit = 0;
        foreach (var field in Fields)
        {
            if (field.Type == GdbFieldType.ObjectId)
                continue;
            if (field.Nullable)
            {
                var isNull = (r[bit / 8] >> (bit % 8) & 1) != 0;
                bit++;
                if (isNull)
                {
                    row[field.Name] = null;
                    continue;
                }
            }
            switch (field.Type)
            {
                case GdbFieldType.String:
                {
                    var length = (int)VarUInt(r, ref p);
                    row[field.Name] = Encoding.UTF8.GetString(r, p, length);
                    p += length;
                    break;
                }
                case GdbFieldType.Geometry or GdbFieldType.Binary or GdbFieldType.Xml:
                {
                    var length = (int)VarUInt(r, ref p);
                    row[field.Name] = r.AsSpan(p, length).ToArray();
                    p += length;
                    break;
                }
                case GdbFieldType.Int16:
                    row[field.Name] = (double)BinaryPrimitives.ReadInt16LittleEndian(r.AsSpan(p));
                    p += 2;
                    break;
                case GdbFieldType.Int32:
                    row[field.Name] = (double)BinaryPrimitives.ReadInt32LittleEndian(r.AsSpan(p));
                    p += 4;
                    break;
                case GdbFieldType.Float32:
                    row[field.Name] = (double)BinaryPrimitives.ReadSingleLittleEndian(r.AsSpan(p));
                    p += 4;
                    break;
                case GdbFieldType.Float64 or GdbFieldType.Date or GdbFieldType.DateOnly or GdbFieldType.TimeOnly:
                    row[field.Name] = BinaryPrimitives.ReadDoubleLittleEndian(r.AsSpan(p));
                    p += 8;
                    break;
                case GdbFieldType.Int64:
                    row[field.Name] = (double)BinaryPrimitives.ReadInt64LittleEndian(r.AsSpan(p));
                    p += 8;
                    break;
                case GdbFieldType.DateTimeOffset:
                    row[field.Name] = BinaryPrimitives.ReadDoubleLittleEndian(r.AsSpan(p));
                    p += 10;
                    break;
                case GdbFieldType.Guid or GdbFieldType.GlobalId:
                    row[field.Name] = null;
                    p += 16;
                    break;
            }
        }
        return row;
    }

    /// <summary>The point of a point geometry; null when it is empty or not a point.</summary>
    public static GeoPoint? Point(GdbField field, byte[]? shape)
    {
        if (shape is null || shape.Length == 0)
            return null;
        var p = 0;
        var type = VarUInt(shape, ref p) & 0xFF;
        if (type is not (1 or 9 or 11 or 21 or 52))
            return null;
        var x = VarUInt(shape, ref p);
        var y = VarUInt(shape, ref p);
        // 0 marks an empty point; the others are stored one up.
        if (x == 0)
            return null;
        return new GeoPoint((y - 1) / field.Scale + field.YOrigin, (x - 1) / field.Scale + field.XOrigin);
    }

    /// <summary>The rings of a polygon (or the parts of a line), in longitude and latitude.</summary>
    public static List<GeoPoint[]> Parts(GdbField field, byte[]? shape)
    {
        var parts = new List<GeoPoint[]>();
        if (shape is null || shape.Length == 0)
            return parts;
        var p = 0;
        var type = VarUInt(shape, ref p);
        var points = (int)VarUInt(shape, ref p);
        if (points == 0)
            return parts;
        var count = (int)VarUInt(shape, ref p);
        if ((type & 0x20000000) != 0)
            VarUInt(shape, ref p); // curves
        for (var i = 0; i < 4; i++)
            VarUInt(shape, ref p); // extent
        var sizes = new int[count];
        var given = 0;
        for (var i = 0; i < count - 1; i++)
            given += sizes[i] = (int)VarUInt(shape, ref p);
        sizes[^1] = points - given;
        long x = 0, y = 0;
        foreach (var size in sizes)
        {
            var part = new GeoPoint[size];
            for (var i = 0; i < size; i++)
            {
                x += VarInt(shape, ref p);
                y += VarInt(shape, ref p);
                part[i] = new GeoPoint(y / field.Scale + field.YOrigin, x / field.Scale + field.XOrigin);
            }
            parts.Add(part);
        }
        return parts;
    }

    private byte[] ReadExactly(int count)
    {
        var buffer = new byte[count];
        _stream.ReadExactly(buffer);
        return buffer;
    }

    private static string Utf16(byte[] b, ref int p)
    {
        var chars = b[p++];
        var text = Encoding.Unicode.GetString(b, p, chars * 2);
        p += chars * 2;
        return text;
    }

    private static double Double(byte[] b, ref int p)
    {
        var value = BinaryPrimitives.ReadDoubleLittleEndian(b.AsSpan(p));
        p += 8;
        return value;
    }

    internal static ulong VarUInt(byte[] b, ref int p)
    {
        ulong value = 0;
        var shift = 0;
        while (true)
        {
            var c = b[p++];
            value |= (ulong)(c & 0x7F) << shift;
            if (c < 0x80)
                return value;
            shift += 7;
        }
    }

    internal static long VarInt(byte[] b, ref int p)
    {
        var c = b[p++];
        var negative = (c & 0x40) != 0;
        long value = c & 0x3F;
        var shift = 6;
        while ((c & 0x80) != 0)
        {
            c = b[p++];
            value |= (long)(c & 0x7F) << shift;
            shift += 7;
        }
        return negative ? -value : value;
    }
}

/// <summary>The .gdbtablx of a table: where each row is, by its object id.</summary>
internal static class GdbIndex
{
    /// <summary>The position in the .gdbtable of each object id (from 1); 0 for an id with no row.</summary>
    public static long[] Offsets(byte[] tablx)
    {
        var blocks = BinaryPrimitives.ReadInt32LittleEndian(tablx.AsSpan(4));
        var size = BinaryPrimitives.ReadInt32LittleEndian(tablx.AsSpan(12));
        var count = Math.Min(blocks * 1024, (tablx.Length - 16) / size);
        var offsets = new long[count];
        for (var i = 0; i < count; i++)
        {
            long value = 0;
            for (var k = size - 1; k >= 0; k--)
                value = value << 8 | tablx[16 + i * size + k];
            offsets[i] = value;
        }
        return offsets;
    }
}
