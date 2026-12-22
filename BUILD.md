# Building PZA Sandbox

1. Install the .NET 11 SDK, and unpack [Meitou 0.44.0 (win-x64)](https://github.com/VlcekM/MeitouClient/releases).
2. Get [LEAF for Meitou](https://github.com/PZA-Mods/LEAFMeitou). It is needed to build, not to run.
3. In this folder, with your own folders filled in as full paths:

```
dotnet publish PZASandbox/src -c Release -r win-x64 --no-self-contained -p:GenerateDependencyFile=false -p:MeitouDir=<Meitou folder> -p:RagdollDir=<this folder>/ActiveRagdoll -p:MotionDir=<this folder>/Motion -p:LeafDir=<LEAFMeitou folder> -o app
```
