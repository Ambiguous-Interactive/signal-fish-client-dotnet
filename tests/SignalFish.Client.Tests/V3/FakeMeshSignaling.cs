namespace SignalFish.Client.Tests.V3
{
    using System.Collections.Generic;
    using System.Text;
    using SignalFish.Client.Core;
    using SignalFish.Client.Protocol;
    using SignalFish.Client.V3;

    /// <summary>
    /// A recording <see cref="IMeshSignaling"/>. While <see cref="Refusal"/>
    /// is set, every command is refused with it and nothing is recorded.
    /// </summary>
    internal sealed class FakeMeshSignaling : IMeshSignaling
    {
        /// <summary>Gets each relayed signal as "to generation json".</summary>
        internal List<string> Signals { get; } = new List<string>();

        internal List<bool> Statuses { get; } = new List<bool>();

        internal int Refused { get; private set; }

        internal AdmissionError? Refusal { get; set; }

        public CommandSend SendSignal(in SignalMessage message)
        {
            if (Refusal.HasValue)
            {
                Refused++;
                return CommandSend.Refused(Refusal.GetValueOrDefault());
            }

            Signals.Add(
                message.To.Substring(message.To.Length - 1)
                    + " "
                    + message.Generation
                    + " "
                    + Encoding.UTF8.GetString(message.Signal.Span)
            );
            return CommandSend.Admitted;
        }

        public CommandSend SendTransportStatus(in TransportStatusMessage message)
        {
            if (Refusal.HasValue)
            {
                Refused++;
                return CommandSend.Refused(Refusal.GetValueOrDefault());
            }

            Statuses.Add(message.Connected);
            return CommandSend.Admitted;
        }
    }
}
