using System;
using System.Reflection;
using HarmonyLib;

namespace EngineFixes.Systems;

/// <summary>Installs an IL manipulator and takes it out again when it did not find its expected shape.</summary>
internal static class ManipulatorInstaller
{
    /// <summary>
    /// Applies <paramref name="manipulatorName"/> (a static method of <paramref name="owner"/>) to <paramref name="target"/> and
    /// removes it again when <paramref name="matched"/> reports that it did not find its expected shape, so a part that fails
    /// closed leaves no patch behind. A manipulator runs inside <c>harmony.Patch</c>, which is why the result is read after it.
    /// </summary>
    /// <returns>True when the manipulator matched and stays installed.</returns>
    public static bool Patch(
        Harmony harmony,
        MethodBase target,
        Type owner,
        string manipulatorName,
        Func<bool> matched,
        int priority = Priority.Normal)
    {
        MethodInfo manipulator = AccessTools.DeclaredMethod(owner, manipulatorName)
            ?? throw new MissingMethodException(owner.FullName, manipulatorName);

        harmony.Patch(target, ilmanipulator: new HarmonyMethod(manipulator) { priority = priority });
        if (matched())
            return true;

        harmony.Unpatch(target, manipulator);
        return false;
    }
}
