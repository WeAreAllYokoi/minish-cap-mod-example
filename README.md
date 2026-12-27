# Minish Cap mod example

A mod for The Legend of Zelda: The Minish Cap (USA) on ADMG-101, made without an SDK for the game.

Emerald Expansion has an SDK that does much of a mod's work. Other games don't, and this mod shows what you can do in
one: run your code before or around a game function, call the game's own functions, and give the game a function written
in C#. In the game, it draws the title screen's copyright line a second time at the top. Everything else it does is in
the host's log, and in a small file it keeps beside the save.

## What it shows

- **Find the game's functions by name.** `GameSurface.cs` looks them up while the game runs, so the mod has no function
  addresses in it. Data in memory has no such lookup here: `RuntimeProofMod.cs` has two addresses. One is the same in
  most GBA games, and the other holds only for the USA version.
- **Run code before a function.** `RuntimeProofMod.cs`, the place to start, hooks `TitleTask`, the title screen's task.
- **Run code around a function, and call another.** It wraps `UpdatePressStartIcon`, then has the game's own
  `DrawDirect` draw the line again.
- **Replace a function the game calls through a pointer.** The sound driver tunes its notes with a C# function.
- **Offer a service to other mods** (a provider), keep a file of the mod's own beside the save, and write to the log.
- **Fail safely.** `verification/` has tests in which a hook and a provider fail on purpose. The game's log names the
  mod and what failed.

## Building

There's no package of ADMG-101's runtime, so the mod builds against a checkout of
[ADMG-101](https://github.com/ADMG-101/ADMG-101). You need the .NET 10 SDK. Set `AdmgPlatformRoot` to the checkout, or
put it in a folder named `admg-101` inside this one. Then

```text
dotnet build RuntimeProof.csproj -c Release
```

makes `bin/Release/net10.0/package/runtime-proof-1.0.1.zip`. Add it on the game's Mods page in the launcher.

## Running the tests

They play the game in the native host, on a save folder of their own. You need PowerShell 7, the game installed in the
launcher, your own ROM of it, and the host built in the ADMG-101 checkout:

```text
dotnet build src/ADMG101.NativeHost -c Release
```

Then, here:

```powershell
.\tools\Invoke-RuntimeModProof.ps1 -Scenario Framework -Rom <your ROM> -AdmgRoot <the ADMG-101 checkout>
```

`Framework` checks everything the mod does. `ProviderFault` and `HookFault` make its provider or its hook fail. Each run
ends by printing what it checked.

## License

MIT. See [LICENSE](LICENSE). The Legend of Zelda is a trademark of Nintendo, and this project isn't affiliated with
Nintendo or Capcom.
