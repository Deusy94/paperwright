using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace Paperwright.Core;

/// <summary>
/// Works around a PDFium defect. When it appends to a PDF that keeps its object index in a stream, as most recent PDFs do,
/// the new index lacks its /Type, its closing "endobj" and the entry for itself. Strict readers then report a damaged file.
/// </summary>
internal static partial class AppendedIndex
{
    [GeneratedRegex(@"^(?<id>\d+) 0 obj\s*<<(?<before>.*)/W\s?\[0 4 1\]/Index\[(?<index>[\d ]+)\]/Length (?<length>\d+)>>stream\r\n", RegexOptions.Singleline)]
    private static partial Regex Header();

    [GeneratedRegex(@"startxref\s+(\d+)\s+%%EOF\s*$")]
    private static partial Regex Ending();

    /// <returns>The completed file, or null if its ending is not as expected.</returns>
    public static byte[]? Complete(byte[] file)
    {
        var ending = Ending().Match(Encoding.Latin1.GetString(file.AsSpan(Math.Max(0, file.Length - 64))));
        if (!ending.Success || !int.TryParse(ending.Groups[1].Value, out var start) || start >= file.Length) return null;
        if (file.AsSpan(start).StartsWith("xref"u8)) return file; // A plain table, which PDFium writes correctly.

        // Every character is one byte in Latin-1, so positions in the text are positions in the file.
        var header = Header().Match(Encoding.Latin1.GetString(file.AsSpan(start)));
        if (!header.Success) return null;
        var length = int.Parse(header.Groups["length"].Value);
        var data = start + header.Length;
        if (data + length > file.Length) return null;

        // Each entry is a 4-byte position and a 1-byte generation.
        Span<byte> self = stackalloc byte[5];
        BinaryPrimitives.WriteInt32BigEndian(self, start);
        self[4] = 0;

        var id = header.Groups["id"].Value;
        using var result = new MemoryStream(file.Length + 64);
        result.Write(file.AsSpan(0, start));
        result.Write(Encoding.Latin1.GetBytes(
            $"{id} 0 obj\r\n<</Type/XRef{header.Groups["before"].Value}/W[0 4 1]/Index[{header.Groups["index"].Value.TrimEnd()} {id} 1]/Length {length + 5}>>stream\r\n"));
        result.Write(file.AsSpan(data, length));
        result.Write(self);
        result.Write(Encoding.Latin1.GetBytes($"\r\nendstream\r\nendobj\r\nstartxref\r\n{start}\r\n%%EOF\r\n"));
        return result.ToArray();
    }
}
