using System.Text;

namespace JeekTools.Agents.Windows.Terminal;

/// <summary>
/// Removes VT escape sequences and control characters from terminal output, keeping text
/// and line breaks. Stateful: an escape sequence split across two chunks is still removed.
/// "\r\n" becomes "\n"; by default a lone "\r" (a progress bar redrawing its line) is
/// dropped so redraws run together on one line instead of producing a line each.
/// </summary>
public sealed class AnsiTextStripper(bool loneCarriageReturnAsNewline = false)
{
    private enum State
    {
        Text,
        Escape,
        Csi,
        String,
        StringEscape,
        Charset,
    }

    private const int MaxStringSequenceLength = 64 * 1024;

    private readonly bool _loneCarriageReturnAsNewline = loneCarriageReturnAsNewline;
    private State _state;
    private bool _pendingCr;
    private int _stringLength;

    /// <summary>Stateless single-shot strip for complete snapshots (menus, shell output, ConPTY errors).</summary>
    public static string StripOnce(string input, bool loneCarriageReturnAsNewline = false)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        var stripper = new AnsiTextStripper(loneCarriageReturnAsNewline);
        var result = stripper.Strip(input);
        if (loneCarriageReturnAsNewline && stripper._pendingCr)
            result += "\n";
        return result;
    }

    public string Strip(string input)
    {
        var output = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            switch (_state)
            {
                case State.Text:
                    if (_pendingCr)
                    {
                        _pendingCr = false;
                        if (ch == '\n')
                        {
                            output.Append('\n');
                            continue;
                        }
                        if (_loneCarriageReturnAsNewline)
                            output.Append('\n');
                    }

                    switch (ch)
                    {
                        case '\u001b':
                            _state = State.Escape;
                            break;
                        case '\u009b':
                            _state = State.Csi;
                            break;
                        case '\u009d' or '\u0090' or '\u0098' or '\u009e' or '\u009f':
                            _state = State.String;
                            _stringLength = 0;
                            break;
                        case '\r':
                            _pendingCr = true;
                            break;
                        case '\n' or '\t':
                            output.Append(ch);
                            break;
                        default:
                            if (!char.IsControl(ch))
                                output.Append(ch);
                            break;
                    }

                    break;

                case State.Escape:
                    if (ch == '\u001b')
                    {
                        _state = State.Escape;
                        break;
                    }
                    _state = ch switch
                    {
                        '[' => State.Csi,
                        // OSC, DCS, SOS, PM, APC: strings terminated by BEL or ST.
                        ']' or 'P' or 'X' or '^' or '_' => State.String,
                        // Character-set designation takes one more byte: ESC ( B.
                        '(' or ')' or '*' or '+' or '-' or '.' or '/' or '#' or '%' => State.Charset,
                        _ => State.Text,
                    };
                    if (_state == State.String)
                        _stringLength = 0;
                    break;

                case State.Csi:
                    // ECMA-48: ESC aborts the current CSI and begins a new escape; CAN/SUB abort to text.
                    if (ch == '\u001b')
                        _state = State.Escape;
                    else if (ch is '\u0018' or '\u001a')
                        _state = State.Text;
                    // Parameters and intermediates run until a final byte in 0x40-0x7E.
                    else if (ch is >= '@' and <= '~')
                        _state = State.Text;
                    break;

                case State.String:
                    if (ch == '\u0007' || ch == '\u009c')
                    {
                        _state = State.Text;
                        _stringLength = 0;
                    }
                    else if (ch == '\u001b')
                    {
                        _state = State.StringEscape;
                    }
                    else if (++_stringLength >= MaxStringSequenceLength)
                    {
                        // Guard against stray unterminated C1/OSC introducers silencing the rest of the log.
                        _state = State.Text;
                        _stringLength = 0;
                    }
                    break;

                case State.StringEscape:
                    _state = ch switch
                    {
                        '\\' or '\u0007' or '\u009c' => State.Text,
                        '\u001b' => State.StringEscape,
                        _ => State.String,
                    };
                    if (_state == State.Text)
                        _stringLength = 0;
                    break;

                case State.Charset:
                    _state = State.Text;
                    break;
            }
        }

        return output.ToString();
    }
}
