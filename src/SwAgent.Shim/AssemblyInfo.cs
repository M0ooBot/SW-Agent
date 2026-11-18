using System.Runtime.CompilerServices;
using System.Runtime.Versioning;

// The shim is a win-x64 executable (SPEC/01 §11); it targets plain net10.0 only so that it can
// reference SwAgent.Core (SPEC/01 §3). Every Windows-only API it calls is fine here.
[assembly: SupportedOSPlatform("windows")]
[assembly: InternalsVisibleTo("SwAgent.Shim.Tests")]
