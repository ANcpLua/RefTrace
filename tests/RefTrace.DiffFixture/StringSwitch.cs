namespace RefTrace.Diff;

// Switches over many strings. The labels of Nibble are too much alike to be told apart by their length and one letter, so the
// compiler asks ComputeStringHash, a method of its own in <PrivateImplementationDetails>. One label of Country changed.
public static class StringSwitch
{
    public static int Nibble(string bits) => bits switch
    {
        "0000" => 0, "0001" => 1, "0010" => 2, "0011" => 3,
        "0100" => 4, "0101" => 5, "0110" => 6, "0111" => 7,
        "1000" => 8, "1001" => 9, "1010" => 10, "1011" => 11,
        "1100" => 12, "1101" => 13, "1110" => 14, "1111" => 15,
        _ => -1
    };

    public static int Country(string code) => code switch
    {
        "at" => 43, "ch" => 41, "de" => 49, "es" => 34, "fr" => 33, "it" => 39, "nl" => 31,
#if NEW
        "gb" => 44,
#else
        "uk" => 44,
#endif
        _ => 0
    };

    public static int Month(string name) => name switch
    {
        "jan" => 1, "feb" => 2, "mar" => 3, "apr" => 4, "may" => 5, "jun" => 6,
        "jul" => 7, "aug" => 8, "sep" => 9, "oct" => 10, "nov" => 11, "dec" => 12,
        _ => 0
    };
}
