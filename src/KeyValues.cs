using System.Text;

namespace Si.ModInspector;

internal sealed record KeyValueEntry(string Key, string? Value, IReadOnlyList<KeyValueEntry>? Children);

/// <summary>Strict reader for the quoted KeyValues text used by Steam app manifests.</summary>
internal static class KeyValues
{
    private const int MaximumDepth = 32;

    internal static IReadOnlyList<KeyValueEntry> Parse(string text)
    {
        var position = 0;
        return ReadEntries(text, ref position, 0);
    }

    private static List<KeyValueEntry> ReadEntries(string text, ref int position, int depth)
    {
        var entries = new List<KeyValueEntry>();
        while (true)
        {
            var (kind, key) = Next(text, ref position);
            if (kind == (depth == 0 ? Token.End : Token.Close))
            {
                return entries;
            }

            if (kind != Token.Text)
            {
                throw new InvalidDataException("Expected a quoted key or a matching brace.");
            }

            var (valueKind, value) = Next(text, ref position);
            if (valueKind == Token.Text)
            {
                entries.Add(new(key, value, null));
            }
            else if (valueKind == Token.Open && depth < MaximumDepth)
            {
                entries.Add(new(key, null, ReadEntries(text, ref position, depth + 1)));
            }
            else
            {
                throw new InvalidDataException($"Key '{key}' has no readable value.");
            }
        }
    }

    private static (Token, string) Next(string text, ref int position)
    {
        while (position < text.Length)
        {
            if (char.IsWhiteSpace(text[position]) || text[position] == '﻿')
            {
                position++;
            }
            else if (text.AsSpan(position).StartsWith("//"))
            {
                var end = text.IndexOf('\n', position);
                position = end < 0 ? text.Length : end;
            }
            else
            {
                break;
            }
        }

        if (position == text.Length)
        {
            return (Token.End, "");
        }

        switch (text[position++])
        {
            case '{':
                return (Token.Open, "");
            case '}':
                return (Token.Close, "");
            case '"':
                var value = new StringBuilder();
                while (position < text.Length)
                {
                    var character = text[position++];
                    if (character == '"')
                    {
                        return (Token.Text, value.ToString());
                    }

                    if (character == '\\' && position < text.Length)
                    {
                        character = text[position++] switch { 'n' => '\n', 't' => '\t', var escaped => escaped };
                    }
                    value.Append(character);
                }
                throw new InvalidDataException("Unterminated quoted value.");
            default:
                throw new InvalidDataException("Unexpected unquoted content.");
        }
    }

    private enum Token
    {
        Text,
        Open,
        Close,
        End
    }
}
