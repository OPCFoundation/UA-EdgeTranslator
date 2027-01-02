/*
Copyright 2021 Microsoft Corporation
*/

namespace OCPPCentralSystem.Models
{
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;

    public class ChargePoint
    {
        /// <summary>More than any real charge point has, as the charge point chooses the IDs.</summary>
        public const int MaxConnectors = 128;

        public string ID { get; set; } = string.Empty;

        /// <summary>The vendor, model and firmware version from the last BootNotification of the charge point.</summary>
        public AssetIdentity Identity { get; set; }

        public ConcurrentDictionary<int, Connector> Connectors { get; set; } = new();

        /// <exception cref="InvalidOperationException">The charge point has too many connectors.</exception>
        public Connector GetOrAddConnector(int id)
        {
            if (!Connectors.ContainsKey(id) && (Connectors.Count >= MaxConnectors))
            {
                throw new InvalidOperationException($"Charge point {ID} has more than {MaxConnectors} connectors.");
            }

            return Connectors.GetOrAdd(id, key => new Connector(key));
        }
    }

    public class Connector
    {
        /// <summary>The transactions kept, as a charge point may never stop them.</summary>
        public const int MaxTransactions = 100;

        private const int MaxMeterReadings = 10;

        // The longest ID in any OCPP version; longer texts are cut.
        private const int MaxTextLength = 255;

        public Connector(int id)
        {
            ID = id;
        }

        public int ID { get; set; }

        public string Status { get; set; } = string.Empty;

        public List<MeterReading> MeterReadings { get; set; } = new();

        public ConcurrentDictionary<int, ChargePointTransaction> CurrentTransactions { get; set; } = new();

        /// <summary>Adds a meter reading and removes the oldest one beyond the limit.</summary>
        public void AddMeterReading(MeterReading reading)
        {
            reading.MeterValueUnit = Cut(reading.MeterValueUnit);
            MeterReadings.Add(reading);

            if (MeterReadings.Count > MaxMeterReadings)
            {
                MeterReadings.RemoveAt(0);
            }
        }

        /// <summary>Adds a transaction and removes those that ended more than a day ago, and the oldest ones beyond <see cref="MaxTransactions"/>.</summary>
        public void AddTransaction(int key, ChargePointTransaction transaction)
        {
            transaction.BadgeID = Cut(transaction.BadgeID);

            CurrentTransactions.TryAdd(key, transaction);

            DateTime ended = DateTime.UtcNow.Subtract(TimeSpan.FromDays(1));
            foreach (KeyValuePair<int, ChargePointTransaction> existing in CurrentTransactions)
            {
                if ((existing.Value.StopTime != DateTime.MinValue) && (existing.Value.StopTime < ended))
                {
                    CurrentTransactions.TryRemove(existing.Key, out _);
                }
            }

            foreach (KeyValuePair<int, ChargePointTransaction> oldest in CurrentTransactions
                .OrderBy(t => t.Value.StartTime)
                .Take(CurrentTransactions.Count - MaxTransactions))
            {
                CurrentTransactions.TryRemove(oldest.Key, out _);
            }
        }

        private static string Cut(string text) => (text?.Length > MaxTextLength) ? text[..MaxTextLength] : text;
    }

    public class MeterReading
    {
        public int MeterValue { get; set; } = -1;

        public string MeterValueUnit { get; set; } = "Wh";

        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    }

    public class ChargePointTransaction
    {
        public int ID { get; set; }

        public string BadgeID { get; set; } = string.Empty;

        public DateTime StartTime { get; set; } = DateTime.UtcNow;

        public DateTime StopTime { get; set; } = DateTime.MinValue;

        public int MeterValueStart { get; set; } = -1;

        public int MeterValueFinish { get; set; } = -1;
    }
}
