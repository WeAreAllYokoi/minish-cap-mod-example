using System.Text.RegularExpressions;
using ADMG101.GameState;
using AGBModern;
using LibRecomp.Mods;

namespace RuntimeProof.Verification;

/// <summary>
/// Native-host scenarios for the mod on The Minish Cap (USA). The host runs them with --scenario on a title
/// with no state layout, so the boundary is the end of each video frame and only input, screenshots and the runtime's APIs are
/// used. The drivers do not reference the mod: they read its log through <see cref="ModManager.LogWritten"/>, its providers
/// through <see cref="ModProviders"/> and <see cref="ModManager.GetServices{T}"/>, and contained faults through
/// <see cref="ModManager.Faults"/>, the way a project hosting any game would.
/// </summary>
public abstract partial class ProofScenario : IScenarioDriver
{
    protected const string ModId = "runtime-proof";

    // The title screen is up from about frame 800 with no input (the 900-frame boot receipt ends on it).
    protected const long TitleShown = 1000;

    private readonly List<string> _modLines = [];
    private bool _attached;
    private long _providerCalls, _providerAnswers;

    public abstract string Name { get; }

    /// <summary>The newest "Frame ..." trace line's counters.</summary>
    protected IReadOnlyDictionary<string, long> Trace { get; private set; } = new Dictionary<string, long>();

    public void OnFrame(IScenarioContext context)
    {
        if (!_attached)
        {
            Attach(context);
        }

        if (context.Frame > 4000)
        {
            context.Finish(ScenarioOutcome.Failed, "The scenario did not finish within 4000 frames.");
            return;
        }

        Step(context);
    }

    protected abstract void Step(IScenarioContext context);

    protected long ProviderCalls => Interlocked.Read(ref _providerCalls);

    protected long ProviderAnswers => Interlocked.Read(ref _providerAnswers);

    protected static bool ModLoaded => ModManager.Loaded.Any(mod => mod.Manifest.Id == ModId);

    protected static string Providers => string.Join(",", ModManager.GetServices<IObserver<VideoFrame>>());

    protected bool SawLine(string start)
    {
        lock (_modLines)
        {
            return _modLines.Any(line => line.StartsWith(start, StringComparison.Ordinal));
        }
    }

    protected long Count(string key) => Trace.TryGetValue(key, out long value) ? value : -1;

    protected static string Describe(IReadOnlyDictionary<string, long> trace) => string.Join(" ", trace.Select(pair => $"{pair.Key}={pair.Value}"));

    /// <summary>Fails the scenario with <paramref name="what"/> unless <paramref name="condition"/> holds; logs either way.</summary>
    protected bool Check(IScenarioContext context, bool condition, string what)
    {
        context.Log($"{(condition ? "PASS" : "FAIL")} {what}");
        if (!condition)
        {
            context.Finish(ScenarioOutcome.Failed, what);
        }

        return condition;
    }

    private void Attach(IScenarioContext context)
    {
        _attached = true;
        ModManager.LogWritten += entry =>
        {
            if (entry.Mod != ModId)
            {
                return;
            }

            lock (_modLines)
            {
                _modLines.Add(entry.Message);
            }

            if (entry.Message.StartsWith("Frame ", StringComparison.Ordinal))
            {
                Trace = Field().Matches(entry.Message).ToDictionary(match => match.Groups[1].Value, match => long.Parse(match.Groups[2].Value));
            }
        };

        // The project's side of the provider contract: every presented frame goes to the first digest provided, and one that
        // throws is retired by the runtime and the next one is used.
        Video.FrameFinished += frame =>
        {
            Interlocked.Increment(ref _providerCalls);
            if (ModProviders.TryInvoke<IObserver<VideoFrame>>(provider => provider.OnNext(frame)))
            {
                Interlocked.Increment(ref _providerAnswers);
            }
        };

        context.Log($"Attached: loaded mods {string.Join(",", ModManager.Loaded.Select(mod => mod.Manifest.Id))}; providers {Providers}");
    }

    [GeneratedRegex(@"(\w+)=(\d+)")]
    private static partial Regex Field();
}

/// <summary>
/// The release build: Hook, Wrap, native function, providers and FrameFinished on the title screen, then Start to the file
/// menu, where the title task and its hook stop running while the native sound tap carries on.
/// </summary>
public class FrameworkScenario : ProofScenario
{
    private IReadOnlyDictionary<string, long>? _onTitle, _leftTitle;

    public override string Name => "runtime-proof-framework";

    /// <summary>Whether the provider fault test build is installed (the primary digest is retired at its 240th frame).</summary>
    protected virtual bool ExpectsRetiredProvider => false;

    protected override void Step(IScenarioContext context)
    {
        switch (context.Frame)
        {
            case 1:
                Check(context, ModLoaded, $"{ModId} is loaded");
                Check(context, Providers == "runtime-proof/primary,runtime-proof/fallback", $"providers in the order the mod provided them: {Providers}");
                break;
            case TitleShown:
                _onTitle = Trace;
                context.Log($"On the title screen: {Describe(_onTitle)}");
                Check(context, Count("titleTask") > 0, "Hook: TitleTask ran through the game's task table and the hook saw it");
                Check(context, Count("wrapper") > 0 && Count("extraDraws") == Count("wrapper"), "Wrap: UpdatePressStartIcon wrapped and DrawDirect called through GuestCall each time");
                Check(context, Count("installs") >= 1 && Count("tap") > 0, "Native function: installed in SoundInfo.MidiKeyToCgbFreq and called by the sound driver");
                Check(context, Count("frames") >= TitleShown - 60, "FrameFinished: the mod counted the frames");
                context.Screenshot("01-title-wrapped-icon-drawn-twice");
                break;
            case TitleShown + 10:
                context.Press(GbaButtons.Start, 6);
                break;
            case TitleShown + 200:
                _leftTitle = Trace;
                break;
            case TitleShown + 260:
                context.Screenshot("02-file-menu-after-start");
                break;
            case TitleShown + 270:
                Finish(context);
                break;
        }
    }

    private void Finish(IScenarioContext context)
    {
        // Step records both checkpoints on earlier frames
        if (_onTitle is not { } onTitle || _leftTitle is not { } leftTitle)
        {
            Check(context, false, "the title and after-Start checkpoints were recorded");
            return;
        }

        var now = Trace;
        context.Log($"After Start: {Describe(leftTitle)} -> {Describe(now)}; provider calls {ProviderCalls}, answered {ProviderAnswers}; providers {Providers}");
        if (!Check(context, now["frames"] > leftTitle["frames"], "the game kept running after leaving the title screen")
            || !Check(context, now["titleTask"] == leftTitle["titleTask"] && now["titleTask"] > onTitle["titleTask"], "Hook: TitleTask stopped with the title task")
            || !Check(context, now["tap"] > onTitle["tap"], $"Native function: still called by the sound driver after the title checkpoint (tap {onTitle["tap"]} -> {now["tap"]})")
            || !Check(context, ProviderAnswers == ProviderCalls && ProviderCalls > TitleShown, "ModProviders: every frame was answered by a provider"))
        {
            return;
        }

        var retired = ModManager.Faults.Where(fault => fault.ModId == ModId && fault.Kind == ModFaultKind.RetiredProvider).ToList();
        if (ExpectsRetiredProvider)
        {
            if (!Check(context, retired.Count == 1 && retired[0].Message.Contains("Deliberate provider fault"), $"Provider fault: one retired provider recorded ({string.Join("; ", retired)})")
                || !Check(context, Providers == "runtime-proof/fallback", $"Provider fault: the primary digest was retired, the fallback answers ({Providers})")
                || !Check(context, ModLoaded && SawLine("ProviderFault "), "Provider fault: the mod stayed loaded, with its hooks, and the game carried on"))
            {
                return;
            }
        }
        else if (!Check(context, retired.Count == 0 && ModManager.Faults.Count == 0, "no faults were contained"))
        {
            return;
        }

        context.Finish(ScenarioOutcome.Passed, $"Hook, Wrap, native function, providers and FrameFinished verified on The Minish Cap{(ExpectsRetiredProvider ? "; the faulting provider was retired and the game carried on" : "")}.");
    }
}

/// <summary>The test build with ADMG101_RUNTIME_PROOF_FAULT=provider: the same checks, plus the primary provider's retirement.</summary>
public sealed class ProviderFaultScenario : FrameworkScenario
{
    public override string Name => "runtime-proof-provider-fault";

    protected override bool ExpectsRetiredProvider => true;
}

/// <summary>
/// The test build with ADMG101_RUNTIME_PROOF_FAULT=hook: the TitleTask hook throws once the wrapper has run 180 times.
/// When the runtime contains the fault (before it writes the save), this checks the mod is named and taken away. That the mod's
/// state was not written and the game stopped is checked from outside, after the process ends (Invoke-RuntimeModProof.ps1).
/// </summary>
public sealed class HookFaultScenario : ProofScenario
{
    private bool _subscribed, _shot;

    public override string Name => "runtime-proof-hook-fault";

    protected override void Step(IScenarioContext context)
    {
        if (!_subscribed)
        {
            _subscribed = true;
            Check(context, ModLoaded, $"{ModId} is loaded");
            ModManager.FaultContained += fault => OnFault(context, fault);
        }

        if (!_shot && Count("wrapper") >= 60)
        {
            _shot = true;
            context.Log($"Before the fault: {Describe(Trace)}");
            context.Screenshot("01-title-before-hook-fault");
        }
    }

    // On the game thread, inside the runtime's containment: the mod is already taken away and the save not yet written.
    private void OnFault(IScenarioContext context, ModFault fault)
    {
        context.Log($"Contained: {fault}");
        if (Check(context, fault is { ModId: ModId, Kind: ModFaultKind.StoppedGame, Where: "TitleTask" }, "Hook fault: the runtime named runtime-proof and TitleTask")
            && Check(context, fault.Message.Contains("Deliberate hook fault"), "Hook fault: the mod's own exception")
            && Check(context, !ModLoaded, "Hook fault: the mod was taken away before the save is written")
            && Check(context, Providers == "", "Hook fault: its providers went with it")
            && Check(context, SawLine("HookFault "), "Hook fault: the mod changed its state to partial before it threw"))
        {
            context.Finish(ScenarioOutcome.Passed, "The faulting hook's mod was named and taken away; the game stops (checked after exit).");
        }
    }
}
