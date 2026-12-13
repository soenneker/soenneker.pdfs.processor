using Soenneker.Pdfs.Processor.Enums;
using Soenneker.Pdfs.Processor.Options;
using Soenneker.Utils.MemoryStream.Abstract;
using System.Buffers;
using System.IO.Compression;
using System.Text;

namespace Soenneker.Pdfs.Processor.Internal;

internal static class PdfDocumentWriter
{
    internal static async ValueTask Write(PdfDocumentModel document, Stream destination, IMemoryStreamUtil memoryStreamUtil,
        CancellationToken cancellationToken)
    {
        if (document.RootReference == null)
            throw new InvalidDataException("The PDF has no catalog reference.");

        if (!destination.CanSeek)
        {
            using MemoryStream buffer = await memoryStreamUtil.Get(cancellationToken);
            await Write(document, buffer, memoryStreamUtil, cancellationToken);
            buffer.Position = 0;
            await buffer.CopyToAsync(destination, cancellationToken);
            await destination.FlushAsync(cancellationToken);
            return;
        }

        PruneUnreachableObjects(document);

        int[] numbers = new int[document.Objects.Count];
        document.Objects.Keys.CopyTo(numbers, 0);
        Array.Sort(numbers);
        var offsets = new long[numbers.Length];
        await WriteAscii(destination, "%PDF-1.7\n%\xE2\xE3\xCF\xD3\n", cancellationToken);

        for (int i = 0; i < numbers.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PdfIndirectObject indirect = document.Objects[numbers[i]];
            offsets[i] = destination.Position;
            await WriteAscii(destination, $"{indirect.Number} {indirect.Generation} obj\n", cancellationToken);

            if (indirect.StreamData != null)
            {
                if (indirect.Value is not PdfDictionary dictionary)
                    throw new InvalidDataException($"PDF stream object {indirect.Number} has no dictionary.");
                dictionary.Items["Length"] = new PdfNumber(indirect.StreamData.Length, true);
                await WriteValue(destination, dictionary, cancellationToken);
                await WriteAscii(destination, "\nstream\n", cancellationToken);
                await destination.WriteAsync(indirect.StreamData, cancellationToken);
                await WriteAscii(destination, "\nendstream\n", cancellationToken);
            }
            else
            {
                await WriteValue(destination, indirect.Value, cancellationToken);
                await WriteAscii(destination, "\n", cancellationToken);
            }

            await WriteAscii(destination, "endobj\n", cancellationToken);
        }

        long xrefOffset = destination.Position;
        long size = numbers.Length == 0 ? 1 : (long)numbers[^1] + 1;
        await WriteAscii(destination, "xref\n0 1\n0000000000 65535 f \n", cancellationToken);
        for (var index = 0; index < numbers.Length;)
        {
            int start = index++;
            while (index < numbers.Length && (long)numbers[index] == (long)numbers[index - 1] + 1)
                index++;
            await WriteAscii(destination, $"{numbers[start]} {index - start}\n", cancellationToken);
            for (int entry = start; entry < index; entry++)
            {
                int number = numbers[entry];
                await WriteAscii(destination, $"{offsets[entry]:0000000000} {document.Objects[number].Generation:00000} n \n", cancellationToken);
            }
        }

        await WriteAscii(destination, $"trailer\n<< /Size {size} /Root {document.RootReference.ObjectNumber} {document.RootReference.Generation} R", cancellationToken);
        if (document.InfoReference != null)
            await WriteAscii(destination, $" /Info {document.InfoReference.ObjectNumber} {document.InfoReference.Generation} R", cancellationToken);
        await WriteAscii(destination, $" >>\nstartxref\n{xrefOffset}\n%%EOF\n", cancellationToken);
        await destination.FlushAsync(cancellationToken);
    }

    internal static void ApplyOutputOptions(PdfDocumentModel document, PdfOutputOptions options, IMemoryStreamUtil memoryStreamUtil)
    {
        if (options.RemoveMetadata)
            document.InfoReference = null;

        PdfDictionary catalog = document.Catalog;
        if (options.RemoveEmbeddedFiles || options.RemoveJavaScriptAndActions)
        {
            PdfDictionary? names = catalog.GetDictionary("Names", document);
            if (options.RemoveEmbeddedFiles)
                names?.Items.Remove("EmbeddedFiles");
            if (options.RemoveJavaScriptAndActions)
                names?.Items.Remove("JavaScript");
        }

        if (options.RemoveJavaScriptAndActions)
        {
            RemoveActions(document);
        }

        foreach (PdfReference pageReference in document.GetPages())
        {
            var page = (PdfDictionary)document.Resolve(pageReference)!;
            if (options.RemoveAnnotations)
                page.Items.Remove("Annots");
            if (options.RemoveJavaScriptAndActions)
                page.Items.Remove("AA");
        }

        RecompressStreams(document, options.Compression, memoryStreamUtil);
    }

    private static void RemoveActions(PdfDocumentModel document)
    {
        var pending = new Stack<PdfValue>(document.Objects.Values.Select(static value => value.Value));
        var visited = new HashSet<PdfValue>(ReferenceEqualityComparer.Instance);
        while (pending.TryPop(out PdfValue? value))
        {
            document.DecodeBudget.CancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(value))
                continue;
            if (value is PdfDictionary dictionary)
            {
                dictionary.Items.Remove("OpenAction");
                dictionary.Items.Remove("AA");
                // A is also used for structure attributes; only remove action dictionaries.
                if (document.Resolve(dictionary.Get("A")) is PdfDictionary action && action.GetName("S", document) != null)
                    dictionary.Items.Remove("A");
                if (dictionary.GetName("S", document) == "JavaScript")
                    dictionary.Items.Clear();
                foreach (PdfValue child in dictionary.Items.Values)
                    pending.Push(child);
            }
            else if (value is PdfArray array)
            {
                foreach (PdfValue child in array.Items)
                    pending.Push(child);
            }
        }
    }

    internal static void SetDecodedStream(PdfIndirectObject streamObject, byte[] decoded, PdfCompressionProfile profile,
        IMemoryStreamUtil memoryStreamUtil)
    {
        var dictionary = (PdfDictionary)streamObject.Value;
        dictionary.Items.Remove("DecodeParms");
        if (profile == PdfCompressionProfile.None)
        {
            dictionary.Items.Remove("Filter");
            streamObject.StreamData = decoded;
            return;
        }

        dictionary.Items["Filter"] = new PdfName("FlateDecode");
        streamObject.StreamData = Compress(decoded, GetCompressionLevel(profile));
    }

    private static void RecompressStreams(PdfDocumentModel document, PdfCompressionProfile profile, IMemoryStreamUtil memoryStreamUtil)
    {
        foreach (PdfIndirectObject streamObject in document.Objects.Values)
        {
            if (streamObject.StreamData == null)
                continue;
            var dictionary = (PdfDictionary)streamObject.Value;
            if (dictionary.Get("DecodeParms") != null)
                continue;

            PdfValue? filter = document.Resolve(dictionary.Get("Filter"));
            if (filter is not null && filter is not PdfName { Value: "FlateDecode" or "Fl" })
                continue;

            byte[] decoded;
            try
            {
                decoded = PdfDocumentReader.DecodeStream(streamObject, document, memoryStreamUtil);
            }
            catch (InvalidDataException)
            {
                continue;
            }
            SetDecodedStream(streamObject, decoded, profile, memoryStreamUtil);
        }
    }

    private static void PruneUnreachableObjects(PdfDocumentModel document)
    {
        var reachable = new HashSet<int>();
        Visit(document.RootReference!, document, reachable);
        if (document.InfoReference != null)
            Visit(document.InfoReference, document, reachable);

        // Dictionary.Remove does not invalidate the key enumerator on modern .NET.
        foreach (int objectNumber in document.Objects.Keys)
        {
            if (!reachable.Contains(objectNumber))
                document.Objects.Remove(objectNumber);
        }
    }

    private static void Visit(PdfValue value, PdfDocumentModel document, HashSet<int> reachable, int depth = 0)
    {
        PdfProcessingLimits.CheckDepth(depth);
        document.DecodeBudget.CancellationToken.ThrowIfCancellationRequested();
        switch (value)
        {
            case PdfReference reference:
                if (!reachable.Add(reference.ObjectNumber) || !document.Objects.TryGetValue(reference.ObjectNumber, out PdfIndirectObject? indirect))
                    return;
                Visit(indirect.Value, document, reachable, depth + 1);
                break;
            case PdfArray array:
                foreach (PdfValue item in array.Items)
                    Visit(item, document, reachable, depth + 1);
                break;
            case PdfDictionary dictionary:
                foreach (PdfValue item in dictionary.Items.Values)
                    Visit(item, document, reachable, depth + 1);
                break;
        }
    }

    private static CompressionLevel GetCompressionLevel(PdfCompressionProfile profile)
    {
        if (profile == PdfCompressionProfile.Fast)
            return CompressionLevel.Fastest;
        if (profile == PdfCompressionProfile.Maximum)
            return CompressionLevel.SmallestSize;
        return CompressionLevel.Optimal;
    }

    private static byte[] Compress(byte[] value, CompressionLevel level)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(checked((int)ZLibEncoder.GetMaxCompressedLength(value.Length)));
        try
        {
            int quality = level switch
            {
                CompressionLevel.Fastest => 1,
                CompressionLevel.SmallestSize => 9,
                _ => -1
            };
            if (!ZLibEncoder.TryCompress(value, buffer, out int written, quality))
                throw new InvalidOperationException("The zlib output exceeded its maximum compressed length.");
            return buffer.AsSpan(0, written).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static async ValueTask WriteValue(Stream destination, PdfValue value, CancellationToken cancellationToken)
    {
        switch (value)
        {
            case PdfNull:
                await WriteAscii(destination, "null", cancellationToken);
                break;
            case PdfBoolean boolean:
                await WriteAscii(destination, boolean.Value ? "true" : "false", cancellationToken);
                break;
            case PdfNumber number:
                await WriteAscii(destination, number.ToString(), cancellationToken);
                break;
            case PdfName name:
                await WriteAscii(destination, "/" + EscapeName(name.Value), cancellationToken);
                break;
            case PdfString text:
                await WriteString(destination, text, cancellationToken);
                break;
            case PdfReference reference:
                await WriteAscii(destination, $"{reference.ObjectNumber} {reference.Generation} R", cancellationToken);
                break;
            case PdfArray array:
                await WriteAscii(destination, "[", cancellationToken);
                for (var index = 0; index < array.Items.Count; index++)
                {
                    if (index > 0) await WriteAscii(destination, " ", cancellationToken);
                    await WriteValue(destination, array.Items[index], cancellationToken);
                }
                await WriteAscii(destination, "]", cancellationToken);
                break;
            case PdfDictionary dictionary:
                await WriteAscii(destination, "<<", cancellationToken);
                foreach ((string key, PdfValue item) in dictionary.Items)
                {
                    await WriteAscii(destination, " /" + EscapeName(key) + " ", cancellationToken);
                    await WriteValue(destination, item, cancellationToken);
                }
                await WriteAscii(destination, " >>", cancellationToken);
                break;
            default:
                throw new InvalidDataException($"Unsupported PDF value type {value.GetType().Name}.");
        }
    }

    private static async ValueTask WriteString(Stream destination, PdfString value, CancellationToken cancellationToken)
    {
        const int chunkSize = 4096;
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(chunkSize, 4L * value.Value.Length + 2));
        try
        {
            var count = 0;
            buffer[count++] = value.Hex ? (byte)'<' : (byte)'(';
            foreach (byte character in value.Value)
            {
                if (buffer.Length - count < 4)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                    count = 0;
                }

                if (value.Hex)
                {
                    buffer[count++] = "0123456789ABCDEF"u8[character >> 4];
                    buffer[count++] = "0123456789ABCDEF"u8[character & 15];
                    continue;
                }

                byte escape = character switch
                {
                    (byte)'(' or (byte)')' or (byte)'\\' => character,
                    10 => (byte)'n',
                    13 => (byte)'r',
                    9 => (byte)'t',
                    8 => (byte)'b',
                    12 => (byte)'f',
                    _ => 0
                };

                if (escape != 0)
                {
                    buffer[count++] = (byte)'\\';
                    buffer[count++] = escape;
                }
                else if (character is < 32 or > 126)
                {
                    buffer[count++] = (byte)'\\';
                    buffer[count++] = (byte)('0' + (character >> 6));
                    buffer[count++] = (byte)('0' + ((character >> 3) & 7));
                    buffer[count++] = (byte)('0' + (character & 7));
                }
                else
                    buffer[count++] = character;
            }

            if (count == buffer.Length)
            {
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                count = 0;
            }
            buffer[count++] = value.Hex ? (byte)'>' : (byte)')';
            await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static string EscapeName(string value)
    {
        static bool RequiresEscape(char c) => c is < '!' or > '~' or '#' or '%' or '/' or '(' or ')' or '<' or '>' or '[' or ']' or '{' or '}';

        int length = value.Length;
        foreach (char c in value)
        {
            if (RequiresEscape(c))
                length = checked(length + 2);
        }

        if (length == value.Length)
            return value;

        // PDF names are decoded as Latin-1 by PdfSyntaxReader.
        return string.Create(length, value, static (destination, name) =>
        {
            const string hex = "0123456789ABCDEF";
            int index = 0;
            foreach (char c in name)
            {
                if (RequiresEscape(c))
                {
                    destination[index++] = '#';
                    destination[index++] = hex[c >> 4];
                    destination[index++] = hex[c & 15];
                }
                else
                    destination[index++] = c;
            }
        });
    }

    private static ValueTask WriteAscii(Stream destination, string value, CancellationToken cancellationToken)
    {
        // Only the built-in MemoryStream guarantees a synchronous in-memory write.
        if (destination.GetType() == typeof(MemoryStream) && value.Length <= 256)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Span<byte> bytes = stackalloc byte[value.Length];
            int written = Encoding.Latin1.GetBytes(value, bytes);
            destination.Write(bytes[..written]);
            return ValueTask.CompletedTask;
        }

        return destination.WriteAsync(Encoding.Latin1.GetBytes(value), cancellationToken);
    }
}
