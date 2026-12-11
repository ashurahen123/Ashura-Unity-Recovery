Place RootProbe.cs inside a Unity Android project, build with IL2CPP for ARM64, then export that APK. Compile both the original probe and the exported probe against the same editor assemblies.

```powershell
dotnet run --artifacts-path "$env:TEMP/roots-original" -p:UnityManaged="$unityManaged" -- original.bin
dotnet run --artifacts-path "$env:TEMP/roots-restored" -p:UnityManaged="$unityManaged" -p:ProbeSource="$export/Assets/Scripts/Assembly-CSharp/RootProbe.cs" -- restored.bin
```

Each 16-byte record contains the float arc, float threshold and double root for the same input, in little-endian order. Compare all values bitwise, treating any two NaNs as equivalent.
