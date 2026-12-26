// Compiler support types netstandard2.0 lacks, so the analyzers can use positional records, with expressions and list
// patterns (the hosted pump engine moved from a net10 test unchanged).

namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit
    {
    }
}

namespace System
{
    internal readonly struct Index : IEquatable<Index>
    {
        private readonly int _value;

        public Index(int value, bool fromEnd = false)
        {
            if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
            _value = fromEnd ? ~value : value;
        }

        public static Index Start => new(0, false);
        public static Index End => new(0, true);
        public static Index FromStart(int value) => new(value, false);
        public static Index FromEnd(int value) => new(value, true);
        public int Value => _value < 0 ? ~_value : _value;
        public bool IsFromEnd => _value < 0;
        public int GetOffset(int length) => IsFromEnd ? length - Value : _value;
        public bool Equals(Index other) => _value == other._value;
        public override bool Equals(object? value) => value is Index index && _value == index._value;
        public override int GetHashCode() => _value;
        public static implicit operator Index(int value) => FromStart(value);
        public override string ToString() => IsFromEnd ? "^" + Value : Value.ToString(Globalization.CultureInfo.InvariantCulture);
    }
}
