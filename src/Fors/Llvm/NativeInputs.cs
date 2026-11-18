using Fors.Checking;
using Fors.Syntax;

namespace Fors.Llvm;

// What the native backend knows of a program and of the standard library's
// Fors-written functions it may compile in: every expression's type, each
// name's type where it is declared, each function's signature with its
// type parameters, the native (or standard function) each call goes to,
// the body behind each standard function's declaration, each native's
// module, and for a standard function the other functions of its module,
// which its body calls by their bare names. HandOrders gives each
// hand-written order's compare by its struct's or enum's declaration, and
// LocalSignatures each local function's signature with its type parameters.
internal sealed record NativeInputs(
  IReadOnlyDictionary<Expression, TypeSymbol> Types,
  IReadOnlyDictionary<Span, TypeSymbol> Declared,
  IReadOnlyDictionary<FunctionDeclaration, FunctionTypeSymbol> Signatures,
  IReadOnlyDictionary<CallExpression, NativeFunctionDeclaration> Natives,
  IReadOnlyDictionary<NativeFunctionDeclaration, FunctionDeclaration> Bodies,
  IReadOnlyDictionary<NativeFunctionDeclaration, string?> Modules,
  IReadOnlyDictionary<FunctionDeclaration, IReadOnlyDictionary<string, FunctionDeclaration>> Siblings,
  IReadOnlyDictionary<(string? Module, string Name), FunctionDeclaration> Standard,
  IReadOnlyDictionary<Expression, TraitTarget> TraitTargets,
  IReadOnlyDictionary<string, TraitDefinition> Traits,
  IReadOnlyDictionary<CallExpression, FunctionDeclaration> FunctionTargets,
  IReadOnlyDictionary<Span, Span> UseDefinitions,
  IReadOnlyList<ProgramNode> ModulePrograms,
  string? ProjectFolder,
  IReadOnlyDictionary<object, FunctionDeclaration> HandOrders,
  IReadOnlyDictionary<Expression, NativeFunctionDeclaration> NativeValues,
  IReadOnlyDictionary<Expression, FunctionDeclaration> GenericFunctionValues,
  IReadOnlyDictionary<FunctionDeclaration, FunctionTypeSymbol> LocalSignatures);
