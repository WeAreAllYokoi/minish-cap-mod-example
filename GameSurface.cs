using System.Reflection;
using LibRecomp;
using LibRecomp.Mods;

namespace RuntimeProof;

/// <summary>
/// The running game's named functions, found at run time instead of compiled in: the generated assembly's
/// <c>RecompiledFuncs.Funcs.Patches</c> slots and its <c>Funcs.Table</c> of addresses. Hooks and wrappers go through the
/// runtime's own <see cref="Mod.Hook"/> and <see cref="Mod.Wrap"/>; this only supplies the slot they take by reference.
/// </summary>
internal sealed class GameSurface
{
    // The names GBARecomp generates for every game (CSharpGenerator): nothing here is specific to one title.
    private const string FuncsType = "RecompiledFuncs.Funcs";

    private delegate void SlotAction(ref RecompFunc slot);

    private readonly Type _patches;
    private readonly Dictionary<string, uint> _addresses;

    private GameSurface(Type funcs)
    {
        Assembly = funcs.Assembly;
        _patches = funcs.GetNestedType("Patches", BindingFlags.Public)
            ?? throw new InvalidDataException($"{FuncsType} has no Patches.");
        var table = funcs.GetField("Table", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as ValueTuple<uint, RecompFunc>[]
            ?? throw new InvalidDataException($"{FuncsType} has no function table.");
        _addresses = [];
        foreach (var (address, function) in table)
        {
            _addresses.TryAdd(function.Method.Name, address & ~1u);
        }
    }

    public Assembly Assembly { get; }

    public int SlotCount => _patches.GetFields(BindingFlags.Public | BindingFlags.Static).Length;

    public int FunctionCount => _addresses.Count;

    /// <summary>Finds the one loaded assembly GBARecomp generated.</summary>
    /// <exception cref="InvalidDataException">None is loaded, or more than one.</exception>
    public static GameSurface Find()
    {
        var found = AppDomain.CurrentDomain.GetAssemblies()
            .Select(assembly => assembly.GetType(FuncsType, throwOnError: false))
            .OfType<Type>()
            .Where(type => type.GetNestedType("Patches", BindingFlags.Public) is not null && type.GetField("Table") is not null)
            .ToList();
        return found is [var funcs]
            ? new GameSurface(funcs)
            : throw new InvalidDataException($"Expected one loaded game assembly with {FuncsType}.Patches, found {found.Count}.");
    }

    /// <summary>The function's ROM address (no Thumb bit), from the game's own table.</summary>
    public uint Address(string name) =>
        _addresses.TryGetValue(name, out uint address) ? address : throw new InvalidDataException($"The game has no function {name}.");

    /// <summary>What calling the function runs now, hooks and wrappers included.</summary>
    public RecompFunc Current(string name) => SlotValue(Slot(name), name);

    public void Hook(Mod mod, string name, RecompFunc hook) => Through(name, (ref RecompFunc slot) => mod.Hook(ref slot, hook, name));

    public void Wrap(Mod mod, string name, RecompWrapper wrapper) =>
        Through(name, (ref RecompFunc slot) => mod.Wrap(ref slot, wrapper, name));

    // The runtime installs its chain into the slot it is given by reference; a static field reached by reflection has no
    // reference to give, so the slot goes through a local and is written back.
    private void Through(string name, SlotAction action)
    {
        var field = Slot(name);
        var slot = SlotValue(field, name);
        action(ref slot);
        field.SetValue(null, slot);
    }

    // Every patch slot starts as the game's own function, so one that holds nothing has been broken
    private static RecompFunc SlotValue(FieldInfo slot, string name) =>
        slot.GetValue(null) as RecompFunc ?? throw new InvalidDataException($"Funcs.Patches.{name} holds no function.");

    private FieldInfo Slot(string name) =>
        _patches.GetField(name, BindingFlags.Public | BindingFlags.Static) is { FieldType: var type } field && type == typeof(RecompFunc)
            ? field
            : throw new InvalidDataException($"The game has no named hook slot Funcs.Patches.{name}.");
}
