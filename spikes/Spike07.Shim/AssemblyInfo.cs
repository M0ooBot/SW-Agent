// Every P/Invoke and COM call in the shim is source-generated (LibraryImport, GeneratedComInterface), as Native AOT
// needs. Turning the runtime's own marshalling off makes that a rule: a declaration the generators cannot handle fails
// the build instead of falling back to runtime marshalling. It is also what lets ComVariant, the blittable VARIANT,
// be passed by value to Connect and Run.
[assembly: System.Runtime.CompilerServices.DisableRuntimeMarshalling]
