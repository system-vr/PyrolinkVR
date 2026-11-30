# Schema generation

One-time / after any schema edit — regenerates both language bindings:

```powershell
# C# (FlatSharp-style FlatBuffers runtime layout, namespace from the .fbs)
protocol\cpp\thirdparty\flatc\flatc.exe --csharp -o protocol\csharp\PyrolinkVR.Protocol protocol\schema\pyrolinkvr.fbs

# C++ (for the NDK client + conformance harness)
protocol\cpp\thirdparty\flatc\flatc.exe --cpp --scoped-enums -o protocol\cpp\conformance\generated protocol\schema\pyrolinkvr.fbs
```

`protocol\cpp\conformance\generated\` is checked in so the C++ side builds without
a codegen step in CI. The C# side generates directly into the library project.

`flatc.exe` is vendored in `protocol\cpp\thirdparty\flatc` (a single binary,
version 25.2.10, matching the Google.FlatBuffers NuGet package version) so the
repo is self-contained offline. Regenerating requires no network.