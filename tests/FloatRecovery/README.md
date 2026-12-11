Run from this directory with Python 3 and the .NET 10 SDK. Set ANDROID_CLANG to the Android NDK clang executable.
Run `python compile.py`, `dotnet run`, then `dotnet run -- verify`. The first run lifts compiler-produced ARM64 method bytes into Recovered.cs. The second compiles and executes the generated code and checks its outputs against the source formulas.
