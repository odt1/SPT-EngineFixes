using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace EngineFixes.Systems;

/// <summary>
/// An awaiter for one scheduler step. A struct implementing this is awaited without boxing, so a render that
/// keeps waiting for the capture flag costs nothing per scheduler pass.
/// </summary>
internal interface IYieldAwaiter : INotifyCompletion
{
    /// <summary>True when the step is already over and the await continues inline.</summary>
    bool IsCompleted { get; }

    /// <summary>Ends the await.</summary>
    void GetResult();
}

/// <summary>
/// The pieces of one icon capture that <see cref="IconCaptureGate"/> sequences. Implemented over a creator's
/// <c>_isIconCreating</c> flag in the game and over a fake in the offline tests.
/// </summary>
/// <typeparam name="TResult">What the capture produces.</typeparam>
/// <typeparam name="TAwaiter">The awaiter of one scheduler step.</typeparam>
internal interface IIconCaptureHost<TResult, TAwaiter>
    where TAwaiter : struct, IYieldAwaiter
{
    /// <summary>The creator-wide "a capture is in progress" flag shared by every render of that creator.</summary>
    bool CaptureHeld { get; set; }

    /// <summary>Gets the capture camera ready; may fault without ever having held the flag.</summary>
    Task PrepareAsync();

    /// <summary>Starts waiting one scheduler step and returns the awaiter for it; must not allocate.</summary>
    TAwaiter GetYieldAwaiter();

    /// <summary>Renders the model; may fault while the flag is held.</summary>
    TResult Capture();
}

/// <summary>
/// EFT's item icon capture serializes renders with a plain flag: wait until it is clear, set it, capture,
/// clear it. A capture that throws leaves it set and every render waiting on it spins forever. This is the same
/// sequence with the clear in a <c>finally</c> that only the render that set the flag reaches, so a faulting
/// owner releases it exactly once and a render that faults before taking it never touches it.
/// </summary>
internal static class IconCaptureGate
{
    private readonly struct YieldAwaitable<TAwaiter>
        where TAwaiter : struct, IYieldAwaiter
    {
        private readonly TAwaiter _awaiter;

        public YieldAwaitable(TAwaiter awaiter)
        {
            _awaiter = awaiter;
        }

        public TAwaiter GetAwaiter()
        {
            return _awaiter;
        }
    }

    /// <summary>Runs one capture under the creator-wide flag; see <see cref="IconCaptureGate"/>.</summary>
    public static async Task<TResult> RunExclusiveAsync<TResult, TAwaiter>(IIconCaptureHost<TResult, TAwaiter> host)
        where TAwaiter : struct, IYieldAwaiter
    {
        await host.PrepareAsync();
        while (host.CaptureHeld)
            await new YieldAwaitable<TAwaiter>(host.GetYieldAwaiter());

        host.CaptureHeld = true;
        try
        {
            await new YieldAwaitable<TAwaiter>(host.GetYieldAwaiter());
            TResult result = host.Capture();
            await new YieldAwaitable<TAwaiter>(host.GetYieldAwaiter());
            return result;
        }
        finally
        {
            host.CaptureHeld = false;
        }
    }
}
