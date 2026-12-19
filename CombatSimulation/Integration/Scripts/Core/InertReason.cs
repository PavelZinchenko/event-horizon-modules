using System.Collections.Generic;
using UnityEngine;

namespace Combat.Integration.Core
{
    // Why the mapper made a device inert. CoreGap: legacy runs it, the core does not yet. DataError: the record cannot
    // work in either simulator. Intended: the device does nothing on purpose.
    public enum InertKind
    {
        CoreGap,
        DataError,
        Intended,
    }

    // Null for a device the core runs.
    public sealed class InertReason
    {
        private InertReason(InertKind kind, string text)
        {
            Kind = kind;
            Text = text;
        }

        public static InertReason Gap(string text) => new InertReason(InertKind.CoreGap, text);
        public static InertReason Data(string text) => new InertReason(InertKind.DataError, text);
        public static InertReason Intended(string text) => new InertReason(InertKind.Intended, text);

        public InertKind Kind { get; }
        public string Text { get; }

        public bool IsError => Kind != InertKind.Intended;

        public override string ToString() => Text;

        // An error for each CoreGap or DataError reason, once per device name and reason in a session: drones respawn,
        // and every battle maps its ships again.
        public static void Log(string owner, in CoreDeviceInfo device)
        {
            var reason = device.InertReason;
            if (reason == null || !reason.IsError)
                return;
            lock (Logged)
            {
                if (!Logged.Add((device.Name, reason.Text)))
                    return;
            }

            Debug.LogError($"Core: {owner}, {device.Name} is inert: {reason.Text} ({reason.Kind})");
        }

        private static readonly HashSet<(string, string)> Logged = new HashSet<(string, string)>();
    }
}
