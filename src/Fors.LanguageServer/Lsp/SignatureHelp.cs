namespace Fors.LanguageServer.Lsp;

internal record SignatureHelp(SignatureInformation[] Signatures, int ActiveSignature, int ActiveParameter);
