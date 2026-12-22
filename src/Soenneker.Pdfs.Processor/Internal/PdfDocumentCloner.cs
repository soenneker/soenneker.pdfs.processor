namespace Soenneker.Pdfs.Processor.Internal;

internal static class PdfDocumentCloner
{
    private static readonly string[] InheritedPageKeys = ["Resources", "MediaBox", "CropBox", "Rotate"];

    internal static PdfDocumentModel CreateDocument(CancellationToken cancellationToken = default)
    {
        var document = new PdfDocumentModel { DecodeBudget = new PdfDecodeBudget(cancellationToken) };
        var catalogReference = new PdfReference(1);
        var pagesReference = new PdfReference(2);
        document.Objects[1] = new PdfIndirectObject
        {
            Number = 1,
            Value = new PdfDictionary(new Dictionary<string, PdfValue>
            {
                ["Type"] = new PdfName("Catalog"),
                ["Pages"] = pagesReference
            })
        };
        document.Objects[2] = new PdfIndirectObject
        {
            Number = 2,
            Value = new PdfDictionary(new Dictionary<string, PdfValue>
            {
                ["Type"] = new PdfName("Pages"),
                ["Kids"] = new PdfArray([]),
                ["Count"] = new PdfNumber(0, true)
            })
        };
        document.RootReference = catalogReference;
        return document;
    }

    internal static PdfReference AddPage(PdfDocumentModel source, PdfReference sourcePageReference, PdfDocumentModel destination,
        Dictionary<int, PdfReference> map)
    {
        PdfDictionary sourcePage = (PdfDictionary)source.Resolve(sourcePageReference)!;

        PdfDictionary destinationPages = (PdfDictionary)destination.Resolve(new PdfReference(2))!;
        var kids = (PdfArray)destinationPages.Items["Kids"];
        PdfReference pageReference;
        int number;
        if (map.TryGetValue(sourcePageReference.ObjectNumber, out PdfReference? mapped) && !kids.Items.Contains(mapped))
        {
            pageReference = mapped;
            number = mapped.ObjectNumber;
        }
        else
        {
            number = NextNumber(destination);
            pageReference = new PdfReference(number);
            destination.Objects[number] = new PdfIndirectObject { Number = number, Value = PdfNull.Instance };
        }
        map[sourcePageReference.ObjectNumber] = pageReference;

        var clonedItems = new Dictionary<string, PdfValue>(sourcePage.Items.Count, StringComparer.Ordinal);
        foreach ((string key, PdfValue value) in sourcePage.Items)
        {
            if (key != "Parent")
                clonedItems[key] = CloneValue(source, destination, value, map);
        }
        CloneInheritedPageValues(source, sourcePage, clonedItems, destination, map);

        clonedItems["Type"] = new PdfName("Page");
        clonedItems["Parent"] = new PdfReference(2);
        destination.Objects[number].Value = new PdfDictionary(clonedItems);

        kids.Items.Add(pageReference);
        destinationPages.Items["Count"] = new PdfNumber(kids.Items.Count, true);
        return pageReference;
    }

    internal static PdfReference CloneReference(PdfDocumentModel source, PdfDocumentModel destination, PdfReference reference,
        Dictionary<int, PdfReference> map, int depth = 0)
    {
        PdfProcessingLimits.CheckDepth(depth);
        if (map.TryGetValue(reference.ObjectNumber, out PdfReference? existing))
            return existing;

        PdfIndirectObject sourceObject = source.ResolveObject(reference);
        int number = NextNumber(destination);
        var destinationReference = new PdfReference(number);
        map[reference.ObjectNumber] = destinationReference;
        var destinationObject = new PdfIndirectObject { Number = number, Value = PdfNull.Instance };
        destination.Objects[number] = destinationObject;
        destinationObject.Value = CloneValue(source, destination, sourceObject.Value, map, depth + 1);
        // Stream and string edits replace entire byte arrays. The merge never mutates their contents.
        destinationObject.StreamData = sourceObject.StreamData;
        return destinationReference;
    }

    internal static PdfValue CloneValue(PdfDocumentModel source, PdfDocumentModel destination, PdfValue value,
        Dictionary<int, PdfReference> map, int depth = 0)
    {
        PdfProcessingLimits.CheckDepth(depth);
        source.DecodeBudget.CancellationToken.ThrowIfCancellationRequested();
        if (value is PdfArray array)
        {
            var items = new List<PdfValue>(array.Items.Count);
            foreach (PdfValue item in array.Items)
                items.Add(CloneValue(source, destination, item, map, depth + 1));
            return new PdfArray(items);
        }

        if (value is PdfDictionary dictionary)
        {
            var items = new Dictionary<string, PdfValue>(dictionary.Items.Count, StringComparer.Ordinal);
            foreach ((string key, PdfValue item) in dictionary.Items)
                items.Add(key, CloneValue(source, destination, item, map, depth + 1));
            return new PdfDictionary(items);
        }

        return value switch
        {
            PdfNull => PdfNull.Instance,
            PdfBoolean boolean => boolean,
            PdfNumber number => number,
            PdfName name => name,
            PdfString text => new PdfString(text.Value, text.Hex),
            PdfReference reference => CloneReference(source, destination, reference, map, depth + 1),
            _ => throw new InvalidDataException($"Unsupported PDF value type {value.GetType().Name}.")
        };
    }

    private static void CloneInheritedPageValues(PdfDocumentModel document, PdfDictionary page, Dictionary<string, PdfValue> result,
        PdfDocumentModel destination, Dictionary<int, PdfReference> map)
    {
        if (page.Get("Parent") is not PdfReference parent)
            return;

        HashSet<int>? visited = null;
        while (document.Resolve(parent) is PdfDictionary current)
        {
            foreach (string key in InheritedPageKeys)
            {
                if (!result.ContainsKey(key) && current.Get(key) is PdfValue inherited)
                    result[key] = CloneValue(document, destination, inherited, map);
            }

            if (current.Get("Parent") is not PdfReference next)
                break;
            visited ??= [parent.ObjectNumber];
            if (!visited.Add(next.ObjectNumber))
                break;
            parent = next;
        }
    }

    private static int NextNumber(PdfDocumentModel document)
    {
        if (document.Objects.Count >= PdfProcessingLimits.MaximumObjects)
            throw new PdfLimitExceededException("The merged PDF exceeds the object limit.");
        // Merge destinations start at 1 and append consecutively until the writer prunes them.
        return document.Objects.Count + 1;
    }
}
