using System.Net.Http.Headers;
using System.Text;

namespace GarageMotor.Tests.Documents;

/// <summary>
/// Arquivos fictícios mínimos e válidos (sem documentos pessoais) para os testes de comprovantes: PDF com cabeçalho e
/// `%%EOF`, PNG com assinatura, IHDR e IEND, JPEG com SOI/EOI. O conteúdo varia pelo marcador para que cada arquivo
/// tenha hash próprio.
/// </summary>
internal static class SyntheticFiles
{
    public const int MaximumBytes = 10 * 1024 * 1024;

    public static byte[] Pdf(string marker = "recibo", int? exactSize = null)
    {
        var head = Encoding.ASCII.GetBytes($"%PDF-1.4\n%{Ascii(marker)}\n1 0 obj << /Type /Catalog >> endobj\n");
        var tail = Encoding.ASCII.GetBytes("trailer << /Root 1 0 R >>\n%%EOF\n");
        var size = exactSize ?? head.Length + tail.Length;
        if (size < head.Length + tail.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(exactSize));
        }

        var content = new byte[size];
        head.CopyTo(content, 0);
        content.AsSpan(head.Length, size - head.Length - tail.Length).Fill((byte)' ');
        tail.CopyTo(content, size - tail.Length);
        return content;
    }

    public static byte[] Png(string marker = "foto")
    {
        var text = Encoding.ASCII.GetBytes($"Comment\0{Ascii(marker)}");
        using var stream = new MemoryStream();
        stream.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(stream, "IHDR", [0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0]);
        WriteChunk(stream, "tEXt", text);
        WriteChunk(stream, "IDAT", [0x78, 0x9C, 0x63, 0xF8, 0xCF, 0xC0, 0x00, 0x00, 0x03, 0x01, 0x01, 0x00]);
        WriteChunk(stream, "IEND", []);
        return stream.ToArray();
    }

    public static byte[] Jpeg(string marker = "nota")
    {
        var comment = Encoding.ASCII.GetBytes(Ascii(marker));
        using var stream = new MemoryStream();
        stream.Write([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00]);
        stream.Write([0xFF, 0xFE, (byte)((comment.Length + 2) >> 8), (byte)(comment.Length + 2)]);
        stream.Write(comment);
        stream.Write([0xFF, 0xD9]);
        return stream.ToArray();
    }

    public static MultipartFormDataContent Form(string? parentKind, Guid? parentId, byte[]? file, string fileName = "recibo.pdf", string mediaType = "application/pdf")
    {
        var form = new MultipartFormDataContent();
        if (parentKind is not null)
        {
            form.Add(new StringContent(parentKind), "parentKind");
        }

        if (parentId is { } id)
        {
            form.Add(new StringContent(id.ToString("D")), "parentId");
        }

        if (file is not null)
        {
            var part = new ByteArrayContent(file);
            part.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            form.Add(part, "file", fileName);
        }

        return form;
    }

    private static string Ascii(string marker) => new([.. marker.Where(character => character is >= ' ' and <= '~')]);

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        var typeBytes = Encoding.ASCII.GetBytes(type);
        stream.Write([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
        stream.Write(typeBytes);
        stream.Write(data);
        var crc = Crc32([.. typeBytes, .. data]);
        stream.Write([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }
}
