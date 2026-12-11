/*
    Copyright (C) 2014-2019 de4dot@gmail.com

    This file is part of NetSpy

    NetSpy is free software: you can redistribute it and/or modify
    it under the terms of the GNU General Public License as published by
    the Free Software Foundation, either version 3 of the License, or
    (at your option) any later version.

    NetSpy is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with NetSpy.  If not, see <http://www.gnu.org/licenses/>.
*/

using System;
using System.Globalization;
using System.Text;

namespace NetSpy.Contracts.Decompiler {
	/// <summary>
	/// Escapes identifiers
	/// </summary>
	public static class IdentifierEscaper {
		const int MAX_IDENTIFIER_LENGTH = 512;
		// NetSpy: must be a valid C# identifier (no '<'/'>') so empty-named members produced by
		// obfuscators don't render as "<<EMPTY_NAME>>" and break the build.
		const string EMPTY_NAME = "__EMPTY_NAME__";

		/// <summary>
		/// Truncates the length of <paramref name="s"/> if it's too long
		/// </summary>
		/// <param name="s">Identifier string</param>
		/// <returns></returns>
		public static string? Truncate(string? s) => Truncate(s, MAX_IDENTIFIER_LENGTH);

		/// <summary>
		/// Truncates the length of <paramref name="s"/> if it's too long
		/// </summary>
		/// <param name="s">Identifier string</param>
		/// <param name="maxLength">Max length</param>
		/// <returns></returns>
		public static string? Truncate(string? s, int maxLength) {
			if (s is null || s.Length <= maxLength)
				return s;

			return s.Substring(0, maxLength) + "…";
		}

		/// <summary>
		/// Escapes an identifier
		/// </summary>
		/// <param name="id">Identifier</param>
		/// <returns></returns>
		public static string Escape(string? id) => Escape(id, false);

		/// <summary>
		/// Escapes an identifier
		/// </summary>
		/// <param name="id">Identifier</param>
		/// <param name="allowSpaces">true to allow spaces</param>
		/// <returns></returns>
		public static string Escape(string? id, bool allowSpaces) => Escape(id, MAX_IDENTIFIER_LENGTH, allowSpaces);

		/// <summary>
		/// Escapes an identifier
		/// </summary>
		/// <param name="id">Identifier</param>
		/// <param name="maxLength">Max length</param>
		/// <param name="allowSpaces">true to allow spaces</param>
		/// <returns></returns>
		public static string Escape(string? id, int maxLength, bool allowSpaces) {
			if (string2.IsNullOrEmpty(id))
				return EMPTY_NAME;

			// C# identifiers cannot start with a digit; compiler-generated hash names do.
			bool leadingDigit = id[0] >= '0' && id[0] <= '9';

			// Common case is a valid string
			int i = 0;
			if (id.Length <= maxLength) {
				for (; ; i++) {
					if (i >= id.Length)
						return leadingDigit ? "_" + id : id;
					if (!IsValidChar(id[i], allowSpaces))
						break;
				}
			}

			// Here if obfuscated or weird string
			var sb = new StringBuilder(id.Length + 10);
			if (leadingDigit)
				sb.Append('_');
			if (i != 0)
				sb.Append(id, 0, i);

			for (; i < id.Length; i++) {
				char c = id[i];
				if (!IsValidChar(c, allowSpaces)) {
					// NetSpy: '<' and '>' appear in compiler-generated names (eg. the
					// iterator/async state machine "<Method>d__1" and "<>4__this"). They're
					// invalid in C# identifiers, so map them to '_' to keep the output
					// buildable. Do it consistently so declarations and uses still match.
					// Any invalid ASCII char ('<', '>', '$', '`', '|', ...) -> '_', consistently.
					if (c < 0x80)
						sb.Append('_');
					else {
						sb.Append(@"\u");
						sb.Append(((ushort)c).ToString("X4"));
					}
				}
				else
					sb.Append(c);
				if (sb.Length >= maxLength)
					break;
			}

			if (sb.Length > maxLength) {
				sb.Length = maxLength;
				sb.Append('…');
			}

			return sb.ToString();
		}

		static bool IsValidChar(char c, bool allowSpaces) {
			// NetSpy: '<' and '>' are printable ASCII but invalid in C# identifiers; force
			// them through the escaping path so compiler-generated names stay buildable.
			// ASCII: only [A-Za-z0-9_] are valid in C# identifiers. Everything else in the
			// ASCII range ('<', '>', '$', '`', '|', '!', ...) is invalid and gets escaped so
			// compiler-generated names stay buildable.
			if (c < 0x80) {
				if ((c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_')
					return true;
				return c == ' ' && allowSpaces;
			}

			switch (char.GetUnicodeCategory(c)) {
			case UnicodeCategory.UppercaseLetter:
			case UnicodeCategory.LowercaseLetter:
			case UnicodeCategory.DecimalDigitNumber:
				return true;

			case UnicodeCategory.OtherLetter:
				// Don't allow Hangul Filler characters
				return c != 0x115F && c != 0x1160 && c != 0x3164 && c != 0xFFA0;

			case UnicodeCategory.TitlecaseLetter:
			case UnicodeCategory.ModifierLetter:
			case UnicodeCategory.NonSpacingMark:
			case UnicodeCategory.SpacingCombiningMark:
			case UnicodeCategory.EnclosingMark:
			case UnicodeCategory.LetterNumber:
			case UnicodeCategory.OtherNumber:
			case UnicodeCategory.SpaceSeparator:
			case UnicodeCategory.LineSeparator:
			case UnicodeCategory.ParagraphSeparator:
			case UnicodeCategory.Control:
			case UnicodeCategory.Format:
			case UnicodeCategory.Surrogate:
			case UnicodeCategory.PrivateUse:
			case UnicodeCategory.ConnectorPunctuation:
			case UnicodeCategory.DashPunctuation:
			case UnicodeCategory.OpenPunctuation:
			case UnicodeCategory.ClosePunctuation:
			case UnicodeCategory.InitialQuotePunctuation:
			case UnicodeCategory.FinalQuotePunctuation:
			case UnicodeCategory.OtherPunctuation:
			case UnicodeCategory.MathSymbol:
			case UnicodeCategory.CurrencySymbol:
			case UnicodeCategory.ModifierSymbol:
			case UnicodeCategory.OtherSymbol:
			case UnicodeCategory.OtherNotAssigned:
			default:
				return false;
			}
		}
	}
}
