namespace Fors.Syntax;

public static class Printer
{
  public static string Print(Expression expression)
  {
    return expression switch
    {
      CallExpression ex => Node("call", [Print(ex.Callee), .. ex.Arguments.Select(Print)]),
      IntLiteralExpression ex => ex.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
      FloatLiteralExpression ex => Floats.Format(ex.Value),
      StringLiteralExpression ex => $"\"{ex.Value}\"",
      InterpolatedStringExpression ex => Node("interp", ex.Parts.Select(Print)),
      OptionalPipeExpression ex => Node("?>>", Print(ex.Value), Print(ex.Stage)),
      PlaceholderPipeExpression ex => Node(">>", Print(ex.Value), Print(ex.Stage)),
      PipedValueExpression => "_",
      JumpExpression ex => Print(ex.Jump),
      NamedArgumentExpression ex => Node($"{NameOrMissing(ex.Name)}:", Print(ex.Value)),
      WithExpression ex => Node("with", [Print(ex.Target), .. ex.Arguments.Select(Print)]),
      BoolLiteralExpression ex => ex.Value ? "true" : "false",
      NoneLiteralExpression => "none",
      NameExpression ex => ex.Name,
      UnaryExpression ex => Node(ex.Operator.Symbol(), Print(ex.Operand)),
      BinaryExpression ex => Node(ex.Operator.Symbol(), Print(ex.Left), Print(ex.Right)),
      EndlessRangeExpression ex => Node("..", Print(ex.Start)),
      RangeExpression ex => ex.Inclusive
        ? Node("..=", Print(ex.Start), Print(ex.End))
        : Node("..", Print(ex.Start), Print(ex.End)),
      ListLiteralExpression ex => Node("list", ex.Elements.Select(Print)),
      IfExpression ex => Node("if", [
        ex.BindPattern is { } bindPattern ? Node("->", Print(ex.Condition), Print(bindPattern))
          : ex.Bind is { } bind ? Node("->", Print(ex.Condition), NameOrMissing(bind)) : Print(ex.Condition),
        Print(ex.Then), .. ex.Else is { } el ? [Print(el)] : Array.Empty<string>()
      ]),
      ForExpression ex => Node("for", ex.Pattern is { } forPattern ? Print(forPattern) : NameOrMissing(ex.Variable),
        Print(ex.Iterable), Print(ex.Body)),
      TupleExpression ex => Node("tuple", ex.Elements.Select(Print)),
      FanOutExpression ex => Node("fan", [Print(ex.Value), .. ex.Stages.Select(Print)]),
      BlockExpression ex => Node("block",
        ex.Statements.Where(s => s is not TupleBindStatement { FromParameter: true }).Select(Print)),
      ParenthesizedExpression ex => Node("paren", Print(ex.Inner)),
      MapLiteralExpression ex => Node("map", ex.Entries.Select(Print)),
      LambdaExpression ex => Node(
        "lambda",
        $"({string.Join(" ", ex.Parameters.Select(Print))})",
        ex.ReturnType is { } returnType ? Print(returnType) : "_",
        Body(ex.Body)
      ),
      ThenExpression ex => Node("then", ex.Pattern is { } thenPattern ? Print(thenPattern) : NameOrMissing(ex.Variable),
        Print(ex.Value), Print(ex.Body)),
      FieldExpression ex => Node(".", Print(ex.Target), NameOrMissing(ex.Name)),
      SpreadExpression ex => Node("..", [Print(ex.Value), .. Without(ex.Without)]),
      ComptimeExpression ex => Node("comptime", Print(ex.Inner)),
      ErrorExpression => Node("error"),
      TryExpression ex => Node("?", Print(ex.Operand)),
      MatchExpression ex => Node("match", [Print(ex.Value), .. ex.Arms.Select(Print)]),
      _ => throw new Exception($"unknown expression: {expression.GetType().Name}")
    };
  }

  public static string Print(Statement statement)
  {
    return statement switch
    {
      ExpressionStatement st => Print(st.Expression),
      BindStatement st => Node("->", [
        Print(st.Value), .. st.IsPublic ? ["pub"] : Array.Empty<string>(),
        .. st.Mutable ? ["mut"] : Array.Empty<string>(), NameOrMissing(st.Name),
        .. st.Type is { } type ? [Print(type)] : Array.Empty<string>()
      ]),
      AssignStatement st => Node("=>", Print(st.Value),
        string.Join(".", [NameOrMissing(st.Name), .. (st.Fields ?? []).Select(f => NameOrMissing(f.Name))])),
      TupleBindStatement st => Node("->", [
        Print(st.Value), .. st.Mutable ? ["mut"] : Array.Empty<string>(), Print(st.Pattern)
      ]),
      TupleAssignStatement st => Node("=>", Print(st.Value), Print(st.Targets)),
      WhileStatement st => Node("while", Print(st.Condition), Print(st.Body)),
      LocalFunctionStatement st => Print(st.Function),
      ContinueStatement => Node("continue"),
      BreakStatement st => st.Value is { } value ? Node("break", Print(value)) : Node("break"),
      ReturnStatement st => st.Value is { } returned ? Node("return", Print(returned)) : Node("return"),
      _ => throw new Exception($"unknown statement: {statement.GetType().Name}")
    };
  }

  public static string Print(TypeNode typeNode)
  {
    return typeNode switch
    {
      NamedType tn => tn.Arguments is { Count: > 0 } arguments
        ? $"{tn.Name}[{string.Join(", ", arguments.Select(Print))}]"
        : tn.Name,
      ListType tn => $"[{Print(tn.Element)}]",
      MapType tn => $"[{Print(tn.Key)}: {Print(tn.Value)}]",
      FunctionType tn => Print(tn),
      ErrorType => "(error)",
      InferredType => "_",
      OptionalType { Inner: FunctionType inner } => $"({Print(inner)})?",
      OptionalType tn => $"{Print(tn.Inner)}?",
      TupleType tn => $"({string.Join(", ", tn.Elements.Select(Print))})",
      _ => throw new Exception($"unknown type node: {typeNode.GetType().Name}")
    };
  }

  public static string Print(FunctionType fn)
  {
    var ret = fn.ReturnType is { } r ? $": {Print(r)}" : "";
    return $"fn({string.Join(", ", fn.Parameters.Select(Print))}){ret}";
  }

  public static string Print(ParameterDeclaration parameterDeclaration) => Attributed(parameterDeclaration.Attributes, Printed(parameterDeclaration));

  private static string Printed(ParameterDeclaration parameterDeclaration)
  {
    var name = parameterDeclaration.Pattern is { } pattern ? Print(pattern) : NameOrMissing(parameterDeclaration.Name);
    return Node(parameterDeclaration.IsComptime ? $"comptime {name}" : name, Print(parameterDeclaration.Type));
  }

  public static string Print(TypeParameter typeParameter)
  {
    return typeParameter.Constraints.Count == 0
      ? NameOrMissing(typeParameter.Name)
      : Node(NameOrMissing(typeParameter.Name), typeParameter.Constraints.Select(Print));
  }

  public static string Print(TraitDeclaration declaration) => Attributed(declaration.Attributes, Printed(declaration));

  private static string Printed(TraitDeclaration declaration)
  {
    return Node(declaration.IsPublic ? "pub trait" : "trait", NameOrMissing(declaration.Name),
      $"({string.Join(" ", declaration.Functions.Select(f => f.Default is { } body
        ? Node("fn", NameOrMissing(f.Name), $"({string.Join(" ", f.Parameters.Select(Print))})",
          ReturnTypeOrNone(f.ReturnType), Body(body.Body))
        : Node("fn", NameOrMissing(f.Name), $"({string.Join(" ", f.Parameters.Select(Print))})",
          ReturnTypeOrNone(f.ReturnType))))})");
  }

  public static string Print(ImplDeclaration declaration) => Attributed(declaration.Attributes, Printed(declaration));

  private static string Printed(ImplDeclaration declaration)
  {
    var head = declaration.TypeParameters.Count > 0
      ? $"[{string.Join(" ", declaration.TypeParameters.Select(Print))}] {Print(declaration.Trait)}"
      : Print(declaration.Trait);
    return Node("impl", head, Print(declaration.Type),
      $"({string.Join(" ", declaration.Functions.Select(Print))})");
  }

  private static string Derives(IReadOnlyList<NamedType> derives) =>
    derives.Count == 0 ? "" : $": {string.Join(" + ", derives.Select(Print))}";

  public static string Print(MatchArm arm)
  {
    return Node(Print(arm.Pattern), Print(arm.Body));
  }

  public static string Print(Pattern pattern)
  {
    return pattern switch
    {
      WildcardPattern => "_",
      BindingPattern p => p.Name,
      LiteralPattern p => Print(p.Value),
      CasePattern { Arguments: null } p => p.Name,
      CasePattern p => Node(p.Name, p.Arguments.Select(Print)),
      NamedPattern p => $"{p.Name}: {Print(p.Pattern)}",
      OrPattern p => Node("|", p.Alternatives.Select(Print)),
      TuplePattern p => $"({string.Join(" ", p.Elements.Select(Print))})",
      ListPattern p => $"[{string.Join(" ", [
        .. p.Prefix.Select(Print), .. p.Rest is { } rest ? [".." + rest.Name] : Array.Empty<string>(),
        .. p.Suffix.Select(Print)])}]",
      _ => throw new Exception($"unknown pattern: {pattern.GetType().Name}")
    };
  }

  public static string Print(EnumDeclaration declaration) => Attributed(declaration.Attributes, Printed(declaration));

  private static string Printed(EnumDeclaration declaration)
  {
    var name = declaration.TypeParameters.Count > 0
      ? $"{NameOrMissing(declaration.Name)} [{string.Join(" ", declaration.TypeParameters.Select(Print))}]"
      : NameOrMissing(declaration.Name);
    name += Derives(declaration.Derives);
    return Node(declaration.IsPublic ? "pub enum" : "enum", name,
      $"({string.Join(" ", declaration.Cases.Select(c => Attributed(c.Attributes, c.Types.Count == 0
        ? NameOrMissing(c.Name)
        : c.ValueNames is { } names
          ? Node(NameOrMissing(c.Name), c.Types.Select((t, i) => Node(names[i].Text, Print(t))))
          : Node(NameOrMissing(c.Name), c.Types.Select(Print)))))})");
  }

  public static string Print(MapEntry mapEntry)
  {
    return Node(Print(mapEntry.Key), Print(mapEntry.Value));
  }

  public static string Print(FunctionDeclaration fn) => Attributed(fn.Attributes, Printed(fn));

  private static string Printed(FunctionDeclaration fn)
  {
    var head = fn.IsPublic ? "pub fn" : "fn";
    if (fn.TypeParameters.Count > 0)
    {
      return Node(
        head,
        NameOrMissing(fn.Name),
        $"[{string.Join(" ", fn.TypeParameters.Select(Print))}]",
        $"({string.Join(" ", fn.Parameters.Select(Print))})",
        ReturnTypeOrNone(fn.ReturnType),
        Body(fn.Body)
      );
    }

    return Node(
      head,
      NameOrMissing(fn.Name),
      $"({string.Join(" ", fn.Parameters.Select(Print))})",
      ReturnTypeOrNone(fn.ReturnType),
      Body(fn.Body)
    );
  }

  // For hot reload: functions' and lambdas' bodies printed as `…`, so what
  // is left is what a running program can't take a change to (see
  // Pipeline.HotReload).
  [ThreadStatic] internal static bool SkipBodies;

  private static string Body(Expression body) => SkipBodies ? "…" : Print(body);

  public static string Print(NativeFunctionDeclaration fn) => Attributed(fn.Attributes, Printed(fn));

  private static string Printed(NativeFunctionDeclaration fn)
  {
    if (fn.TypeParameters.Count > 0)
    {
      return Node(
        "native fn",
        NameOrMissing(fn.Name),
        $"[{string.Join(" ", fn.TypeParameters.Select(Print))}]",
        $"({string.Join(" ", fn.Parameters.Select(Print))})",
        ReturnTypeOrNone(fn.ReturnType)
      );
    }

    return Node(
      "native fn",
      NameOrMissing(fn.Name),
      $"({string.Join(" ", fn.Parameters.Select(Print))})",
      ReturnTypeOrNone(fn.ReturnType)
    );
  }

  public static string Print(UseDeclaration use)
  {
    var printed = PrintUse(use);
    return use.IsPublic ? $"(pub {printed[1..]}" : printed;
  }

  private static string PrintUse(UseDeclaration use)
  {
    var path = string.Join('.', use.Path.Select(Print));
    if (use.Alias is not null)
    {
      return Node("use", path, "->", Print(use.Alias));
    }

    if (use.Items is not null)
    {
      var items = use.Items.Select(Print);
      return Node("use", path, $"({string.Join(' ', items)})");
    }

    return Node("use", path);
  }

  public static string Print(UseName useName)
  {
    return NameOrMissing(useName.Text);
  }

  public static string Print(UseItem useItem)
  {
    if (useItem.Alias is not null)
    {
      return Node(Print(useItem.Name), "->", Print(useItem.Alias));
    }

    return Print(useItem.Name);
  }

  public static string Print(ProgramNode programNode)
  {
    var uses = programNode.Uses.Select(Print);
    var functions = programNode.Functions.Select(Print);
    var structs = programNode.Structs.Select(Print);
    var enums = programNode.Enums.Select(Print);
    var nativeFunctions = programNode.NativeFunctions.Select(Print);
    var traits = programNode.Traits.Select(Print);
    var impls = programNode.Impls.Select(Print);
    var tests = programNode.Tests.Select(t => Attributed(t.Attributes, Node("test", $"\"{t.Name}\"", Print(t.Body))));
    var aliases = programNode.TypeAliases.Select(Print);
    var statements = programNode.Statements.Select(Print);
    return string.Join("\n",
      [.. uses, .. aliases, .. structs, .. enums, .. traits, .. impls, .. functions, .. nativeFunctions, .. tests,
        .. statements]);
  }

  // `(type Pair [T] (tuple T T))`
  public static string Print(TypeAliasDeclaration declaration) => Attributed(declaration.Attributes, Printed(declaration));

  private static string Printed(TypeAliasDeclaration declaration)
  {
    var name = declaration.TypeParameters.Count > 0
      ? $"{NameOrMissing(declaration.Name)} [{string.Join(" ", declaration.TypeParameters.Select(Print))}]"
      : NameOrMissing(declaration.Name);
    return Node(declaration.IsPublic ? "pub type" : "type", name, Print(declaration.Type));
  }

  public static string Print(StructDeclaration declaration) => Attributed(declaration.Attributes, Printed(declaration));

  private static string Printed(StructDeclaration declaration)
  {
    var name = declaration.TypeParameters.Count > 0
      ? $"{NameOrMissing(declaration.Name)} [{string.Join(" ", declaration.TypeParameters.Select(Print))}]"
      : NameOrMissing(declaration.Name);
    name += Derives(declaration.Derives);
    var members = declaration.Fields.Select(f => Attributed(f.Attributes, f.Default is { } value
      ? Node(NameOrMissing(f.Name), Print(f.Type), Print(value))
      : Node(NameOrMissing(f.Name), Print(f.Type)))).ToList();
    foreach (var embed in declaration.Embeds.Reverse())
    {
      members.Insert(embed.Index, Node("..", [Print(embed.Type), .. Without(embed.Without)]));
    }

    return Node(declaration.IsPublic ? "pub struct" : "struct", name, $"({string.Join(" ", members)})");
  }

  // `(@Range (min: 13)) (x int)`: the attributes in front of what they're on.
  private static string Attributed(IReadOnlyList<AttributeNode> attributes, string text) =>
    attributes.Count == 0
      ? text
      : $"{string.Join(" ", attributes.Select(a => Node("@" + a.Name, a.Arguments.Select(Print))))} {text}";

  private static IEnumerable<string> Without(IReadOnlyList<UseName> names) =>
    names.Count == 0 ? [] : [Node("without", names.Select(n => n.Text))];

  private static string Node(string head, params IEnumerable<string> children)
  {
    return $"({string.Join(" ", [head, .. children])})";
  }

  private static string NameOrMissing(string name)
  {
    return string.IsNullOrEmpty(name) ? "<missing>" : name;
  }

  private static string ReturnTypeOrNone(TypeNode? returnType)
  {
    return returnType is { } t ? Print(t) : "none";
  }
}
