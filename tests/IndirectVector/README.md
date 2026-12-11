Copy VectorReturnProbe.cs into the Assets folder of a Unity 2022.3 Android project. Build for ARM64 with IL2CPP and export the APK with Ashura.

Run the following from this directory, setting UnityManaged to the editor Data/Managed/UnityEngine directory. Use separate build outputs so each run compiles its own source.
```powershell
dotnet run --artifacts-path "$env:TEMP/vector-reference" -p:UnityManaged="$unityManaged" -- reference.bin
dotnet run --artifacts-path "$env:TEMP/vector-export" -p:UnityManaged="$unityManaged" -p:ProbeSource="$export/Assets/Scripts/Assembly-CSharp/VectorReturnProbe.cs" -- export.bin
Get-FileHash reference.bin, export.bin
```

The hashes should match. Each file contains 8,192 IEEE 754 single-precision results from two interface implementations.
