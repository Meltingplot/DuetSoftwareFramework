using System.Text.Json.Nodes;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Whole-line comments of the print emulation (<see cref="FakeFirmware.EmulatePrinting"/>): the layer number that slicer comments give, which RRF
/// reports as job.layer. Ground truth is RRF 00da63feb (Meltingplot fork)
/// </summary>
internal sealed partial class FakeGCodes
{
    /// <summary>
    /// Start strings of the comments that RRF processes, in the order it checks them (GCodes::ProcessWholeLineComment, GCodes3.cpp:1251-1265)
    /// </summary>
    private static readonly string[] CommentStartStrings =
    [
        "printing object", "MESH", "process", "stop printing object", "layer", "LAYER", "; --- layer", "BEGIN_LAYER_OBJECT z=", "HEIGHT", "PRINTING",
        "REMAINING_TIME", "LAYER_CHANGE"
    ];

    /// <summary>
    /// Current layer, see PrintMonitor::currentLayer: 0 until a comment gives the layer, set to 0 when a print starts (PrintMonitor::StartedPrint,
    /// PrintMonitor.cpp:346-351)
    /// </summary>
    private uint _currentLayer;

    /// <summary>
    /// Process a whole-line comment (Q0), see GCodes::ProcessWholeLineComment (GCodes3.cpp:1249-1370), which RRF runs for Q0 on every channel
    /// (GCodes::HandleQcode, GCodes2.cpp:5088-5106). The first start string that the comment begins with (case-sensitive, StringStartsWith in
    /// RRFLibraries) and that is not followed by a letter or underscore decides; spaces and colons after it are skipped. Emulated are the layer
    /// numbers: "layer" counts from 1, "LAYER" and "; --- layer" from 0, a negative number is ignored (PrintMonitor::SetLayerNumber,
    /// PrintMonitor.cpp:363-372), and "LAYER_CHANGE" counts up (PrintMonitor::LayerChange, PrintMonitor.cpp:381-386). The number is read like StrToI32
    /// with an optional sign and decimal digits, clamped to Int32Max (SafeStrtod.cpp:96-118 in RRFLibraries). Not emulated: objects (M486 is not
    /// emulated either), the layer height and the slicer's time left
    /// </summary>
    /// <param name="code">Comment code</param>
    private void ProcessWholeLineComment(FakeCode code)
    {
        if (!firmware.EmulatePrinting)
        {
            return;
        }

        string fullText = (code.Comment ?? string.Empty).TrimStart(' ');
        for (int i = 0; i < CommentStartStrings.Length; i++)
        {
            string start = CommentStartStrings[i];
            if (!fullText.StartsWith(start, System.StringComparison.Ordinal))
            {
                continue;
            }

            string text = fullText[start.Length..];
            if (text.Length > 0 && (char.IsAsciiLetter(text[0]) || text[0] == '_'))
            {
                continue;
            }

            text = text.TrimStart(' ', ':');
            switch (i)
            {
                case 4:
                case 5:
                case 6:
                    int length = (text.StartsWith('-') || text.StartsWith('+')) ? 1 : 0;
                    while (length < text.Length && char.IsAsciiDigit(text[length]))
                    {
                        length++;
                    }
                    if (long.TryParse(text[..length], System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture,
                        out long layer) && layer >= 0)
                    {
                        layer = System.Math.Min(layer, int.MaxValue);
                        _currentLayer = (uint)((i == 4) ? layer : layer + 1);
                    }
                    break;

                case 11:
                    _currentLayer++;
                    break;
            }
            break;
        }
    }

    /// <summary>
    /// Report the layer of the print as job.layer, which RRF reports while it prints and the layer is not 0 (PrintMonitor.cpp:79). Called with every
    /// status update while <see cref="FakeFirmware.EmulatePrinting"/> is set
    /// </summary>
    public void UpdateJobLayer()
    {
        int? layer = (IsPrinting && _currentLayer != 0) ? (int)_currentLayer : null;
        if (layer is int value)
        {
            if (Model.GetNumber("job.layer") != value)
            {
                Model.SetLive("job.layer", JsonValue.Create(value));
            }
        }
        else if (Model.HasValue("job.layer"))
        {
            Model.SetLive("job.layer", null);
        }
    }
}
