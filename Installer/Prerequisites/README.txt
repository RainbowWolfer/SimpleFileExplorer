Optional Offline .NET Desktop Runtime Installers (matches CodeDependencies.iss)
================================================================================

If you want an offline installer bundle, place the matching Microsoft official
installer in this folder using the expected filename below. When present, the
Inno Setup script automatically bundles it with `dontcopy nocompression` and
extracts it only if the target machine does not already meet the minimum version.
When absent, the installer downloads and verifies the runtime online.

.NET 10.0.16 Desktop Runtime:
- x64:   dotnet100desktop_x64.exe
         SHA-256: cb64d47d25e65b95d9a33acacabc8742bf432db2cc687e0642765566fc3a3fd3
- arm64: dotnet100desktop_arm64.exe
         SHA-256: cae8e21887118a85a315b8138e5d98dbad261b8586c264a90ffd9a4a718d0b17

(Offline *.exe files in this directory are ignored by .gitignore.)
