using System.Xml;
using System.Xml.Linq;

namespace Antiphon.Checkpoints;

/// <summary>Shared lexical restrictions for every checkpoint XML consumer.</summary>
public static class SecureXml
{
    /// <summary>Project and repeat-request files.</summary>
    public const int MaxDocumentCharacters = 16 * 1024 * 1024;

    /// <summary>
    /// TRX documents (CARD-2586): the same number as ReceiptFile's 64 MiB byte bound on the read, so every TRX the
    /// bounded reader admits can be parsed. A real rc TRX reached 21 MB; the 16 Mi project limit refused it.
    /// </summary>
    public const int MaxTrxDocumentCharacters = 64 * 1024 * 1024;

    private static XmlReaderSettings Settings(int maxCharactersInDocument) => new()
    {
        CheckCharacters = true,
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersFromEntities = 0,
        MaxCharactersInDocument = maxCharactersInDocument,
    };

    public static XDocument Parse(string text, bool preserveLiteralLineEndings = false, int maxCharactersInDocument = MaxDocumentCharacters)
    {
        var settings = Settings(maxCharactersInDocument);
        using var validation = XmlReader.Create(new StringReader(text), settings);
        if (!preserveLiteralLineEndings)
            return XDocument.Load(validation);

        // XmlTextReader preserves literal CR/CRLF but admits illegal numeric
        // references. Validate first and discard normalized values, then project
        // the original text. DTDs/custom entities never reach the projection.
        while (validation.Read()) { }
        using var literal = new XmlTextReader(new StringReader(text))
        {
            DtdProcessing = settings.DtdProcessing,
            XmlResolver = null,
            EntityHandling = EntityHandling.ExpandCharEntities,
            Normalization = false,
        };
        using var projection = XmlReader.Create(literal, Settings(maxCharactersInDocument));
        return XDocument.Load(projection);
    }
}
