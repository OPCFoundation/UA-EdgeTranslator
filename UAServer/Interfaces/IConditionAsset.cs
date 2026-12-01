namespace Opc.Ua.Edge.Translator.Interfaces
{
    using Opc.Ua.Edge.Translator.Models;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Optional contract for eventing assets whose conditions can be acknowledged,
    /// enabled and disabled, and refreshed. The host maps the OPC UA condition methods
    /// (Acknowledge, Enable, Disable, ConditionRefresh) onto it. Results are OPC UA status codes.
    /// </summary>
    public interface IConditionAsset : IEventingAsset
    {
        /// <summary>Acknowledges the condition event identified by <paramref name="eventId"/>.</summary>
        Task<uint> AcknowledgeAsync(byte[] eventId, string comment, string acknowledgerId, CancellationToken cancellationToken = default);

        /// <summary>Enables or disables the condition <paramref name="conditionName"/> of <paramref name="source"/>.</summary>
        Task<uint> SetConditionEnabledAsync(string source, string conditionName, bool enable, CancellationToken cancellationToken = default);

        /// <summary>
        /// Returns the current state of every active, or inactive and unacknowledged, condition,
        /// without reporting it through <see cref="IEventingAsset.AlarmReceived"/>.
        /// </summary>
        Task<IReadOnlyList<AlarmEvent>> RefreshConditionsAsync(CancellationToken cancellationToken = default);
    }
}