using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DuetAPI;
using DuetAPI.Commands;
using DuetControlServer.Link.Protocol;
using DuetControlServer.Link.Protocol.Shared;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Snapshot of a G/M/T-code the fake firmware received from DSF.
/// DSF keeps changing its code instances after they have been sent, so only a copy is kept
/// </summary>
public sealed class FakeCode
{
    /// <summary>
    /// Take a snapshot of a code that DSF is about to send
    /// </summary>
    /// <param name="code">Code from DSF</param>
    /// <param name="maxCodeLength">Maximum length of a binary code</param>
    internal FakeCode(DuetAPI.Commands.Code code, int maxCodeLength)
    {
        Channel = code.Channel;
        Type = code.Type;
        MajorNumber = code.MajorNumber;
        MinorNumber = (code.MinorNumber >= 0) ? code.MinorNumber : null;
        Flags = code.Flags;
        LineNumber = code.LineNumber;
        FilePosition = code.FilePosition;
        Parameters = [.. code.Parameters];
        Comment = (code.Type == CodeType.Comment) ? SentComment(code.Comment) : null;
        Text = code.ToString();

        // Same length that the SPI adapter writes and that RRF stores in its code buffer
        BinaryLength = Writer.GetCodeSize(code, maxCodeLength, Consts.ProtocolVersion);
    }

    /// <summary>
    /// Channel of the code
    /// </summary>
    public CodeChannel Channel { get; }

    /// <summary>
    /// Type of the code. Whole-line comments are sent as Q0 in binary form, see <see cref="CodeType.Comment"/>
    /// </summary>
    public CodeType Type { get; }

    /// <summary>
    /// Major code number
    /// </summary>
    public int? MajorNumber { get; }

    /// <summary>
    /// Minor code number or null if there is none
    /// </summary>
    public int? MinorNumber { get; }

    /// <summary>
    /// Code flags as set by DSF
    /// </summary>
    public CodeFlags Flags { get; }

    /// <summary>
    /// Line number of the code
    /// </summary>
    public long? LineNumber { get; }

    /// <summary>
    /// File position of the code
    /// </summary>
    public long? FilePosition { get; }

    /// <summary>
    /// Parameters of the code
    /// </summary>
    public IReadOnlyList<CodeParameter> Parameters { get; }

    /// <summary>
    /// Text of a whole-line comment (Q0) as RRF receives it, null for other codes: the comment without its semicolon, trimmed and cut to
    /// <see cref="Consts.MaxCommentLength"/> bytes on a UTF-8 character boundary (Writer.cs:141-165)
    /// </summary>
    public string? Comment { get; }

    /// <summary>
    /// Cut a comment as DSF does when it writes it as Q0 (Writer.cs:141-165)
    /// </summary>
    private static string SentComment(string? comment)
    {
        byte[] asUnicode = System.Text.Encoding.UTF8.GetBytes((comment ?? string.Empty).Trim());
        int length = asUnicode.Length;
        if (length > Consts.MaxCommentLength)
        {
            length = Consts.MaxCommentLength;
            while (length > 0 && (asUnicode[length] & 0xC0) == 0x80)
            {
                length--;
            }
        }
        return System.Text.Encoding.UTF8.GetString(asUnicode, 0, length);
    }

    /// <summary>
    /// Text representation of the code when it was sent
    /// </summary>
    public string Text { get; }

    /// <summary>
    /// Length of the binary code in bytes
    /// </summary>
    public int BinaryLength { get; }

    /// <summary>
    /// Epoch that RRF stamped on the code when it stored it in its ring, from the tag of its Code packet that passed the filter (CE-9, the free
    /// BufferedCodeHeader.padding). Null for an untagged code
    /// </summary>
    public byte? Stamp { get; internal set; }

    /// <summary>
    /// <see cref="System.Diagnostics.Stopwatch"/> timestamp of the receipt of the code (<see cref="FakeFirmware.GetReceivedCodes"/>)
    /// </summary>
    public long ReceivedTimestamp { get; internal set; }

    /// <summary>
    /// <see cref="System.Diagnostics.Stopwatch"/> timestamp of the spin of the emulated main task that started to execute the code, 0 if it has not been
    /// executed (<see cref="FakeFirmware.GetExecutedCodes"/>)
    /// </summary>
    public long ExecutedTimestamp { get; internal set; }

    /// <summary>
    /// Whether a print was being processed (PrintMonitor::IsPrinting) when the emulated main task started to execute the code, false if it has not been
    /// executed. A job code that RRF executes outside a print is not part of the print: RRF takes it on File (SbcInterface::FillBuffer from
    /// GCodes::StartNextGCode, GCodes.cpp:770 at RRF 00da63feb), but cannot pause it (GCodes2.cpp:1378-1382) and runs no stop.g at its end
    /// </summary>
    public bool ExecutedWhilePrinting { get; internal set; }

    /// <summary>
    /// Whether this code comes from a macro file
    /// </summary>
    public bool IsFromMacro => Flags.HasFlag(CodeFlags.IsFromMacro);

    /// <summary>
    /// Command without parameters, e.g. G4 or M581.1. This is what code handlers are registered for
    /// </summary>
    public string Command => (Type == CodeType.Comment) ? "Q0" : $"{(char)Type}{MajorNumber}" + ((MinorNumber is not null) ? $".{MinorNumber}" : string.Empty);

    /// <summary>
    /// Check if a parameter is present
    /// </summary>
    /// <param name="letter">Parameter letter</param>
    /// <returns>Whether the parameter is present</returns>
    public bool HasParameter(char letter) => Parameters.Any(parameter => parameter.Letter == letter);

    /// <summary>
    /// Get a parameter
    /// </summary>
    /// <param name="letter">Parameter letter</param>
    /// <returns>Parameter or null if not present</returns>
    public CodeParameter? GetParameter(char letter) => Parameters.FirstOrDefault(parameter => parameter.Letter == letter);

    /// <summary>
    /// Command as printed by RRF in front of error messages, see BinaryParser::PrintCommand
    /// </summary>
    internal string PrintCommand => (MajorNumber is not null) ? $"{(char)Type}{MajorNumber.Value.ToString(CultureInfo.InvariantCulture)}" + ((MinorNumber is not null) ? $".{MinorNumber}" : string.Empty) : string.Empty;

    /// <inheritdoc />
    public override string ToString() => Text;
}
