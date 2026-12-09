namespace EngineFixes.Systems;

/// <summary>What a caller must do after <see cref="IntLease.Step"/> decided on the current lease state.</summary>
internal enum LeaseStep
{
    /// <summary>Nothing to write.</summary>
    None = 0,

    /// <summary>Write <see cref="IntLease.Applied"/> to the target setting.</summary>
    Write = 1,

    /// <summary>Write <see cref="IntLease.Prior"/> back: the lease ended and the setting still holds a different applied value.</summary>
    Restore = 2,

    /// <summary>The lease ended but somebody else changed the setting meanwhile, so it is left alone.</summary>
    Preserved = 3,
}

/// <summary>
/// One temporarily overridden integer setting (a Unity global such as the frame limit or the background
/// loading priority). The override is level-triggered: callers state every pass whether it is wanted and with
/// which value, and the lease decides when to capture, retarget and restore. The prior value is restored only
/// while the setting still holds the value this lease wrote ("external change wins"), so EngineFixes never
/// fights the game's own settings code or another mod.
/// </summary>
internal struct IntLease
{
    /// <summary>True while the override is in effect.</summary>
    public bool Active;

    /// <summary>The setting's value captured when the lease began.</summary>
    public int Prior;

    /// <summary>The value this lease last wrote (or found already in place).</summary>
    public int Applied;

    /// <summary>
    /// Advances the lease. Mutates <see cref="Active"/>, <see cref="Prior"/> and <see cref="Applied"/>; the
    /// caller performs the returned write.
    /// </summary>
    /// <param name="wanted">Whether the override should be in effect right now.</param>
    /// <param name="desired">The value to hold while wanted.</param>
    /// <param name="current">The setting's current value.</param>
    public LeaseStep Step(bool wanted, int desired, int current)
    {
        if (!Active)
        {
            if (!wanted)
                return LeaseStep.None;

            Active = true;
            Prior = current;
            Applied = desired;
            return current == desired ? LeaseStep.None : LeaseStep.Write;
        }

        if (wanted)
        {
            // Somebody else owns the setting now, or nothing changed: never fight over it.
            if (desired == Applied || current != Applied)
                return LeaseStep.None;

            Applied = desired;
            return LeaseStep.Write;
        }

        Active = false;
        if (current != Applied)
            return LeaseStep.Preserved;

        // The setting already holds the value to restore, so there is nothing to write back.
        return Applied == Prior ? LeaseStep.None : LeaseStep.Restore;
    }
}

/// <summary>
/// Pure decisions behind the loading-time priority and frame-limit overrides (no Unity, no game types).
/// </summary>
internal static class FrameCapPolicy
{
    /// <summary>Lowest limit an enabled override uses; smaller positive settings are raised to it.</summary>
    public const int MinLimit = 60;

    /// <summary>Highest limit an override uses.</summary>
    public const int MaxLimit = 360;

    /// <summary>
    /// Maps the configured frame limit to the value applied while a map loads. 0 (or negative) is the vanilla
    /// sentinel and yields 0 (no override); 1-59 become 60; values above 360 become 360.
    /// </summary>
    public static int ResolveLimit(int configured)
    {
        if (configured <= 0)
            return 0;
        if (configured < MinLimit)
            return MinLimit;
        return configured > MaxLimit ? MaxLimit : configured;
    }

    /// <summary>The frame limit override holds only while a map load scope is open and a limit is configured.</summary>
    public static bool WantsFrameCap(int mapLeases, int resolvedLimit) => mapLeases > 0 && resolvedLimit > 0;

    /// <summary>
    /// The priority override holds while a map scope is open, and through a loot-bundle scope only when the
    /// selected mode includes loot.
    /// </summary>
    public static bool WantsPriority(int mapLeases, int lootLeases, bool includeLoot)
        => mapLeases > 0 || (includeLoot && lootLeases > 0);
}
