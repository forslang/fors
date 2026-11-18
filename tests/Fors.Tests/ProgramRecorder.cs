using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace Fors.Tests;

// With FORS_RECORD_PROGRAMS naming a folder, every program the tests run
// through Pipeline.Run (without a path, input or arguments) is saved there
// once, named by its hash: a corpus for bench/native_check.py, which runs
// each on the VM and natively and compares them.
internal static class ProgramRecorder
{
  [ModuleInitializer]
  internal static void Start()
  {
    if (Environment.GetEnvironmentVariable("FORS_RECORD_PROGRAMS") is not { Length: > 0 } folder)
    {
      return;
    }

    Directory.CreateDirectory(folder);
    Pipeline.ProgramRun = source =>
    {
      var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)))[..16] + ".fors";
      var path = Path.Combine(folder, name);
      try
      {
        if (!File.Exists(path))
        {
          File.WriteAllText(path, source);
        }
      }
      catch (IOException)
      {
        // another test wrote the same program at the same moment
      }
    };
  }
}
