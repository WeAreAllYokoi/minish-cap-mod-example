using System.Text;
using System.Text.Json;
using AGBModern;
using LibRecomp;
using LibRecomp.Guest;
using LibRecomp.Mods;
using NativeCall = ADMG101.ModApi.Guest.NativeCall;

namespace RuntimeProof;

/// <summary>
/// One mod built against the runtime and its mod API only (LibRecomp, AGBModern and ADMG101.ModApi), on a game that is
/// not Emerald, using every part of the mod framework through the game's own execution paths.
/// <list type="bullet">
/// <item>Hook: <c>TitleTask</c>, the title screen's task, which the main loop calls through its task table.</item>
/// <item>Wrap: <c>UpdatePressStartIcon</c>. In the USA build it draws the title screen's "(C)2004,2005 Nintendo" line (sprite
/// 511, frame 1; PRESS START blinks separately). After the game draws it, the wrapper draws it a second time at the top of the
/// screen through the game's own <c>DrawDirect</c>, called with <see cref="GuestCall"/>.</item>
/// <item>Native function: a C# <c>u32(u8, u8, u8)</c> function written into the sound driver's
/// <c>SoundInfo.MidiKeyToCgbFreq</c>, the pointer the driver's <c>MPlayMain</c> calls to tune a PSG channel to a note; it runs
/// the game's <c>MidiKeyToCgbFreq</c> it replaced through <see cref="GuestCall"/> and returns its frequency.</item>
/// <item>Providers: two <see cref="IObserver{VideoFrame}"/> frame digests, the second a fallback for the first, for a project
/// to call through <see cref="ModProviders"/>.</item>
/// <item><see cref="Mod.FrameFinished"/>: installs the native function and writes a trace line every 60 frames.</item>
/// </list>
/// The fault paths exist only in the test build (FaultTests=true) and are chosen by ADMG101_RUNTIME_PROOF_FAULT.
/// </summary>
public sealed class RuntimeProofMod : IMod
{
    // The m4a sound driver's fixed IWRAM word holding its SoundInfo, and that structure's lock value and note-tuning pointer.
    // These belong to Nintendo's GBA sound library, which most GBA games use; tmc's src/gba/m4a.c has the same layout.
    private const uint SoundInfoPointer = 0x03007FF0;
    private const uint SoundIdent = 0x68736D53;
    private const uint MidiKeyToCgbFreqOffset = 0x30;
    private const string TappedFunction = "MidiKeyToCgbFreq";

    // gOamCmd and the sprite UpdatePressStartIcon draws in the USA build (tmc: include/affine.h, src/title.c). The runtime has
    // no data-symbol lookup, so these are this build's addresses, checked against the ROM header at load.
    private const uint OamCommand = 0x03001010;
    private const uint OamCommandY = OamCommand + 2;
    private const uint TitleIconSprite = 511;
    private const ushort SecondCopyY = 24;
    private const string GameCode = "BZME";

    private readonly Counters _counters = new();
    private GameSurface? _game;
    private GameSurface Game => _game ?? throw new InvalidOperationException("The mod has not loaded yet.");
    private Mod? _mod;
    private Mod LoadedMod => _mod ?? throw new InvalidOperationException("The mod has not loaded yet.");
    private uint _nativeAddress;
    private uint _replaced;
    private string? _savePath;
    private string _state = "complete";
#if FAULT_TESTS
    private readonly string _fault = Environment.GetEnvironmentVariable("ADMG101_RUNTIME_PROOF_FAULT") ?? "none";
#endif

    public void Load(Mod mod)
    {
        _mod = mod;
        string code = Encoding.ASCII.GetString(Memory.ROM.AsSpan(0xAC, 4));
        if (code != GameCode)
        {
            throw new InvalidDataException($"This proof is for The Minish Cap (USA, {GameCode}); the ROM is {code}.");
        }

        _game = GameSurface.Find();
        mod.Log.Info($"Resolved assembly=\"{Game.Assembly.GetName().Name}\" slots={Game.SlotCount} functions={Game.FunctionCount} game={code}");

        Game.Hook(mod, "TitleTask", OnTitleTask);
        mod.Log.Info($"Hooked function=TitleTask address=0x{Game.Address("TitleTask"):X8}");

        Game.Wrap(mod, "UpdatePressStartIcon", DrawIconTwice);
        mod.Log.Info($"Wrapped function=UpdatePressStartIcon address=0x{Game.Address("UpdatePressStartIcon"):X8}");

        _nativeAddress = mod.RegisterNativeFunction("MidiKeyToCgbFreqTap", "u32(u8, u8, u8)", TapMidiKeyToCgbFreq);
        mod.Log.Info($"Registered native=MidiKeyToCgbFreqTap address=0x{_nativeAddress:X8} signature=u32(u8,u8,u8) owner={Recomp.NativeFunctionOwner(_nativeAddress)}");

        bool providerFault = false;
#if FAULT_TESTS
        providerFault = _fault == "provider";
#endif
        var primary = new FrameDigest("primary", mod, providerFault);
        var fallback = new FrameDigest("fallback", mod, faults: false);
        // One mod's providers are asked in the order it provides them, so the fallback comes second
        mod.Provide<IObserver<VideoFrame>>(primary);
        mod.Provide<IObserver<VideoFrame>>(fallback);
        mod.Log.Info($"Provided type=IObserver<VideoFrame> names={primary},{fallback}");

        mod.FrameFinished += OnFrameFinished;
        mod.SaveLoaded += save =>
        {
            _savePath = save.Path;
            mod.Log.Info($"SaveLoaded existed={save.Existed} path=\"{save.Path}\"");
        };
        mod.SaveWritten += save =>
        {
            mod.Log.Info($"SaveWritten path=\"{save.Path}\"");
            WriteState();
        };
        mod.Quitting += () =>
        {
            mod.Log.Info($"Quitting {_counters}");
            WriteState();
        };
#if FAULT_TESTS
        mod.Log.Warn($"FaultTestBuild fault={_fault}");
#endif
    }

    private void OnTitleTask(RecompContext ctx)
    {
        _counters.TitleTask++;
#if FAULT_TESTS
        if (_fault == "hook" && _counters.Wrapper >= 180)
        {
            // State the mod would persist, changed halfway: it must never reach the save directory.
            _state = "partial";
            LoadedMod.Log.Warn($"HookFault {_counters} state={_state}");
            throw new InvalidOperationException("Deliberate hook fault (fault test): TitleTask hook threw.");
        }
#endif
    }

    private void DrawIconTwice(RecompContext ctx, RecompFunc next)
    {
        next(ctx);
        _counters.Wrapper++;
        GuestContext.Run(ctx, guest =>
        {
            ushort y = guest.Read16(OamCommandY);
            guest.Write16(OamCommandY, SecondCopyY);
            GuestCall.Invoke(guest, "DrawDirect", Game.Current("DrawDirect"), [TitleIconSprite, 1]);
            guest.Write16(OamCommandY, y);
        });
        _counters.ExtraDraws++;
    }

    // The game's MidiKeyToCgbFreq(chanNum, key, fineAdjust) is compiled C, so it returns to the C# frame that calls it. (The
    // driver's hand-written MPlayMain is not: it returns through a trampoline after its link register was reused, which the
    // runtime can only follow by unwinding to SoundMain, so a native function cannot call it.)
    private ulong TapMidiKeyToCgbFreq(NativeCall call)
    {
        var (frequency, _) = GuestCall.Invoke((GuestContext)call.Context, TappedFunction, Recomp.LookupFunc(_replaced), [call[0], call[1], call[2]]);
        if (_counters.Tap++ == 0)
        {
            LoadedMod.Log.Info($"FirstTap chan={call[0]} key={call[1]} fine={call[2]} frequency=0x{frequency:X} target=0x{_replaced:X8}");
        }

        return frequency;
    }

    private void OnFrameFinished()
    {
        _counters.Frames++;
        InstallTap();
        if (_counters.Frames % 60 == 0)
        {
            LoadedMod.Log.Info($"Frame {_counters}");
        }
    }

    // The driver sets MidiKeyToCgbFreq when it initialises, so the tap goes in once that has happened, and again if the driver
    // puts the game's function back. Only a SoundInfo that is not locked by a running SoundMain is touched.
    private void InstallTap()
    {
        uint info = Memory.Read32(SoundInfoPointer);
        if (info >> 24 is not (0x02 or 0x03) || Memory.Read32(info) != SoundIdent)
        {
            return;
        }

        uint current = Memory.Read32(info + MidiKeyToCgbFreqOffset);
        if (current == _nativeAddress || (current & ~1u) != Game.Address(TappedFunction))
        {
            return;
        }

        _replaced = current;
        Memory.Write32(info + MidiKeyToCgbFreqOffset, _nativeAddress);
        _counters.Installs++;
        LoadedMod.Log.Info($"NativeInstalled soundInfo=0x{info:X8} pointer=MidiKeyToCgbFreq replaced=0x{current:X8} native=0x{_nativeAddress:X8} frame={_counters.Frames}");
    }

    // What the mod keeps beside the save. Written only while the mod is loaded: when a save is written, and when the game quits.
    private void WriteState()
    {
        if (_savePath is null)
        {
            return;
        }

        string path = _savePath + ".runtime-proof.json";
        File.WriteAllText(path, JsonSerializer.Serialize(new { state = _state, counters = _counters.ToString() }));
        LoadedMod.Log.Info($"StateWritten state={_state} path=\"{path}\"");
    }

    private sealed class Counters
    {
        public long Frames, TitleTask, Wrapper, ExtraDraws, Tap, Installs;

        public override string ToString() =>
            $"frames={Frames} titleTask={TitleTask} wrapper={Wrapper} extraDraws={ExtraDraws} tap={Tap} installs={Installs}";
    }

    /// <summary>A digest of each presented frame's pixels: reads the frame, changes nothing in the game.</summary>
    private sealed class FrameDigest(string name, Mod mod, bool faults) : IObserver<VideoFrame>
    {
        private long _frames;

        public void OnNext(VideoFrame frame)
        {
            if (faults && _frames == 240)
            {
                mod.Log.Warn($"ProviderFault name={name} frames={_frames}");
                throw new InvalidOperationException($"Deliberate provider fault (fault test): {this} threw.");
            }

            uint hash = 2166136261;
            foreach (uint word in frame.Lines)
            {
                hash = (hash ^ word) * 16777619;
            }

            if (++_frames % 300 == 0)
            {
                mod.Log.Info($"Digest name={name} frames={_frames} hash=0x{hash:X8}");
            }
        }

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }

        public override string ToString() => $"runtime-proof/{name}";
    }
}
