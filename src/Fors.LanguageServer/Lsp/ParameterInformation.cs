namespace Fors.LanguageServer.Lsp;

// The label is a [start, end) pair of offsets into the signature's label,
// so a parameter is found even when its text appears twice.
internal record ParameterInformation(int[] Label);
