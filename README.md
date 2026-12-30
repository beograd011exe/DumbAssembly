![DumbAssembly - SmartAssembly .NET Deobfuscator](assets/banner.webp)

# DumbAssembly

A static deobfuscator for .NET Framework programs protected with SmartAssembly 8.x. It reads the input file, never runs it, and writes a cleaned copy that decompiles to readable C#.

## What it does

| Protection | Result |
|---|---|
| Control flow | Spliced code moved back, fake conditional branches folded, dead code dropped |
| Import hiding | Proxy delegates replaced with the original calls |
| String encryption | Strings decrypted and put back as literals |
| Resource encryption | Resources merged back into the assembly |
| Embedded assemblies | Extracted as DLLs next to the output |
| Error reporting | Generated `try`/`catch` wrappers and the reporting runtime removed |
| Names | Replaced with valid C# names, taken from context where possible |
| Anti-ILDASM, watermark | Attributes removed |

Encryption keys and constants are read from the input file, not hardcoded.

## Usage

Download `dumbassembly.exe` from [Releases](../../releases/latest) (Windows x64, no .NET installation needed), then run:

```
dumbassembly <in.exe|in.dll> [out dir]
```

Without an output folder, results go to `<name>_clean` in the current directory. The input is never overwritten. The output folder contains:

- the cleaned assembly
- extracted DLLs; keep them next to the cleaned program, which needs them to run
- `rename-map.txt`, listing every old name and its replacement

The exit code is 0 on success and 1 if there were problems, which are printed.

## Good to know

- **Original names are gone.** SmartAssembly deletes them. Names such as `Dispose`, `get_Title` or `SaveButton_Click` are recovered from overrides, properties and event handlers. Everything else gets a generic name like `Class94`.
- **SmartAssembly reporting stops working.** Calls to its `ReportException` and `ReportUsage` become no-ops, and unhandled crashes show the standard .NET dialog.
- **Signatures are dropped.** Any change invalidates strong name and Authenticode signatures, so the output is unsigned and Windows or antivirus software may warn about it.
- **Names used through reflection** as strings may break after renaming.

## Tested with

One large WinForms application protected with SmartAssembly 8.5.1 (.NET Framework 4.8, about 32,000 methods). All reachable strings and imports were restored, and the cleaned program started and worked in basic use. Other 8.x builds may work. SmartAssembly 6 and older, which encrypt with DES, are not supported.

If a file fails, open an issue with the SmartAssembly version and the tool's output. Please don't upload software you have no right to share.

## Build

Requires the .NET 10 SDK.

```
dotnet build -c Release
dotnet run -c Release -- --selftest
```

| File | Purpose |
|---|---|
| `Flow.cs` | Control flow cleanup |
| `Stripper.cs` | Imports, strings, resources, error reporting, runtime removal |
| `Renamer.cs` | Name recovery and renaming |
| `SelfTest.cs` | Check that flow cleanup preserves behaviour |

## Legal

For security research, interoperability, and recovering your own software. Use it only on files you are allowed to analyze. This project is not affiliated with Red Gate Software; SmartAssembly is their trademark.

## Credits

- The original C++ `dumbassembly` by arc_, whose write-up of the older protection was the starting point. This is a new implementation and contains none of its code.
- [dnlib](https://github.com/0xd4d/dnlib) (MIT), used to read and write assemblies.

## License

[MIT](LICENSE)
