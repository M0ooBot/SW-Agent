using System.Runtime.CompilerServices;
using System.Runtime.Versioning;

// The shim is a win-x64 executable (SPEC/01 §11); it targets plain net10.0 only so that it can
// reference SwAgent.Core (SPEC/01 §3). Every Windows-only API it calls is fine here.
[assembly: SupportedOSPlatform("windows")]
[assembly: InternalsVisibleTo("SwAgent.Shim.Tests")]

// Every P/Invoke and COM call in the shim is source-generated (LibraryImport, GeneratedComInterface), as Native AOT
// needs. Turning the runtime's own marshalling off makes that a rule: a declaration the generators cannot handle
// fails the build instead of falling back to runtime marshalling. It is also what lets ComVariant, the blittable
// VARIANT, be passed by value to the Task Scheduler's Connect and Run (spike 7).
[assembly: DisableRuntimeMarshalling]
