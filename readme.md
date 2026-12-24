# Yaz0Sharp

Yaz0 compression and decompression for the Nintendo titles that use it (*Breath of the Wild*,
*Super Mario Odyssey*, and most Wii and Wii U games).

```csharp
byte[] original = File.ReadAllBytes(@"…\romfs\Actor\Pack\Animal_Bear_A.sbactorpack");
byte[] pack = Yaz0.Decompress(original);

byte[] packed = Yaz0.Compress(pack, alignment: Yaz0.GetAlignment(original));
```

## Matching the shipped bytes

`CompressNintendo` reproduces the compressors behind Breath of the Wild's files, on Wii U and Switch. There are two:
`NintendoEncoder.Exhaustive` for `.smubin`, `.sblwp` and `.sbfttf`, and `NintendoEncoder.Lazy` (the default) for
everything else. Pass the original's alignment.

```bash
dotnet run -c Release --project tests/Yaz0Sharp.Verify -- <romfs> nintendo
```

## Build

```bash
dotnet build Yaz0Sharp.sln -c Release
```

## Licence

AGPL-3.0-or-later. See [license.md](license.md).
