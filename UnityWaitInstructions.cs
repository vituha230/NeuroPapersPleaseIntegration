#pragma warning disable CS0436 // These managed instructions replace unavailable IL2CPP Unity wait types.

using System;
using System.Diagnostics;

namespace UnityEngine
{
    // Papers Please's IL2CPP metadata does not contain these Unity-only types.
    // NeuroSDK's IL2CPP coroutine wrapper can consume these managed instructions.
    public sealed class WaitForSeconds : global::CustomYieldInstruction
    {
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private readonly float _seconds;

        public WaitForSeconds(float seconds)
        {
            _seconds = seconds;
        }

        public override bool keepWaiting => _stopwatch.Elapsed.TotalSeconds < _seconds;
    }

    public sealed class WaitForSecondsRealtime : global::CustomYieldInstruction
    {
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private readonly float _seconds;

        public WaitForSecondsRealtime(float seconds)
        {
            _seconds = seconds;
        }

        public override bool keepWaiting => _stopwatch.Elapsed.TotalSeconds < _seconds;
    }

    public sealed class WaitUntil : global::CustomYieldInstruction
    {
        private readonly Func<bool> _predicate;

        public WaitUntil(Func<bool> predicate)
        {
            _predicate = predicate ?? throw new ArgumentNullException(nameof(predicate));
        }

        public override bool keepWaiting => !_predicate();
    }
}

#pragma warning restore CS0436
