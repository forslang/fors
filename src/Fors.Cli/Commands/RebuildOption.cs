using System.CommandLine;

namespace Fors.Cli.Commands;

// `--rebuild`, on the commands that build: everything compiled again, as
// `dotnet build --no-incremental` and `go build -a` do, using nothing
// earlier builds kept: not what the last build read (Pipeline.BuildInputs),
// not clang's stamp, not comptime results from the cache (which are run
// again, and kept for the next build).
public static class RebuildOption
{
  public static Option<bool> Create() =>
    new("--rebuild") { Description = "build everything again, using nothing earlier builds kept" };

  public static void Apply(bool rebuild)
  {
    NativeBuild.Rebuild = rebuild;
    Pipeline.IgnoreComptimeCache = rebuild;
  }
}
