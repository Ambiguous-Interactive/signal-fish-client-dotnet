#nullable enable
namespace SignalFish.Client.V3
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using SignalFish.Client.Protocol;

    /// <summary>Where an indexed incarnation is in its life.</summary>
    internal enum SenderIndexStatus : byte
    {
        /// <summary>Sentinel for <c>default(SenderIndexStatus)</c>; not a status.</summary>
        [Obsolete(
            "This value only exists so the enum default (0) is not a status. Use Live, Superseded, or Departed."
        )]
        None = 0,

        /// <summary>The current incarnation of a room member.</summary>
        Live = 1,

        /// <summary>
        /// A newer incarnation of the same player was announced. The old
        /// index stays valid until a frame with a newer index arrives.
        /// </summary>
        Superseded = 2,

        /// <summary>
        /// <c>PlayerLeft</c> ended this incarnation. Its index stays valid
        /// until its frames and gaps cover <c>final_seq</c>.
        /// </summary>
        Departed = 3,
    }

    /// <summary>
    /// The room-scoped map from compact <c>sender_index</c> to player
    /// incarnation (signal-fish-server #2049). The server gives each new
    /// incarnation (a join, a seat-fill join, or a reconnect) the next
    /// value of a per-room counter and never reuses one while the room
    /// lives. The rules, as this table applies them:
    /// a snapshot (<c>RoomJoined</c>, <c>Reconnected</c>,
    /// <c>SpectatorJoined</c>) replaces the whole table, and
    /// <c>PlayerJoined</c> and <c>PlayerReconnected</c> add to it;
    /// <c>PlayerLeft</c> marks the incarnation departed, and its index
    /// stays valid while delivery accountability holds its terminal
    /// watermark; after a reconnect the old index stays valid for the old
    /// incarnation's data and is retired at the first frame with a newer
    /// index of the same player; the owner clears the table on a room or
    /// spectator change and at the end of the connection; an unknown or
    /// retired index is a protocol violation. Memory is bounded by
    /// <see cref="MaxEntries"/>: an insert into a full table first drops
    /// entries accountability no longer needs, then evicts the
    /// lowest-index departed entry, then the lowest-index superseded one.
    /// </summary>
    internal sealed class SenderIndexTable
    {
        private readonly struct Entry
        {
            internal Guid PlayerId { get; }

            internal uint? Epoch { get; }

            internal SenderIndexStatus Status { get; }

            internal bool IsRetiring => Status != SenderIndexStatus.Live;

            internal Entry(Guid playerId, uint? epoch, SenderIndexStatus status)
            {
                PlayerId = playerId;
                Epoch = epoch;
                Status = status;
            }

            internal bool IsIncarnation(Guid playerId, uint? epoch)
            {
                return PlayerId == playerId && Epoch == epoch;
            }

            internal Entry WithStatus(SenderIndexStatus status)
            {
                return new Entry(PlayerId, Epoch, status);
            }

            /// <summary>
            /// Whether accountability still needs this entry: a live entry
            /// always; a departed one while its terminal watermark is
            /// held; a superseded one while its player is still tracked.
            /// </summary>
            internal bool IsRetainedBy(DeliveryAccountability accountability)
            {
                switch (Status)
                {
                    case SenderIndexStatus.Departed:
                        return Epoch.HasValue
                            && accountability.HoldsDeparted(PlayerId, Epoch.GetValueOrDefault());
                    case SenderIndexStatus.Superseded:
                        return accountability.TracksSender(PlayerId);
                    default:
                        return true;
                }
            }
        }

        /// <summary>
        /// Most entries one room's table keeps: two per seat of the largest
        /// legal roster (256). Live entries never exceed the roster, so the
        /// rest are departed or superseded incarnations whose final frames
        /// may still arrive.
        /// </summary>
        internal const int MaxEntries = 512;

        /// <summary>Gets the number of indexes the table holds.</summary>
        internal int Count => _entries.Count;

        private readonly Dictionary<uint, Entry> _entries = new Dictionary<uint, Entry>();
        private readonly List<uint> _scratch = new List<uint>();
        private readonly HashSet<Guid> _snapshotPlayers = new HashSet<Guid>();
        private int _retiringCount;

        /*
            True when the last snapshot listed one player at more than one
            index (one the engine refused that still applied under
            Observe): its live entries can then hold an older incarnation.
        */
        private bool _sharedPlayers;

        /// <summary>
        /// Checks a compact room snapshot before it is applied: every
        /// player carries an index and no two players share one. Null
        /// means valid.
        /// </summary>
        internal static string? ValidateSnapshot(string source, IReadOnlyList<PlayerInfo>? players)
        {
            int count = players?.Count ?? 0;
            HashSet<uint> seen = new HashSet<uint>();
            for (int i = 0; i < count; i++)
            {
                PlayerInfo player = players![i];
                string? missing = RequiredIndex(source, player, out uint index);
                if (missing != null)
                {
                    return missing;
                }

                if (!seen.Add(index))
                {
                    return "lifecycle violation: compact "
                        + source
                        + " assigns sender_index "
                        + Format(index)
                        + " to more than one player";
                }
            }

            return null;
        }

        /// <summary>
        /// Gets the status of one index (the enum default when the table
        /// does not hold it).
        /// </summary>
        internal SenderIndexStatus StatusOf(uint index)
        {
            return _entries.TryGetValue(index, out Entry entry) ? entry.Status : default;
        }

        /// <summary>Whether the table names <paramref name="index"/>.</summary>
        internal bool Contains(uint index)
        {
            return _entries.ContainsKey(index);
        }

        /// <summary>The index of one incarnation, if the table names it.</summary>
        internal uint? IndexOf(Guid playerId, uint? epoch)
        {
            foreach (KeyValuePair<uint, Entry> pair in _entries)
            {
                if (pair.Value.IsIncarnation(playerId, epoch))
                {
                    return pair.Key;
                }
            }

            return null;
        }

        /// <summary>The index of a player's live incarnation, if any.</summary>
        internal uint? LiveIndex(Guid playerId)
        {
            foreach (KeyValuePair<uint, Entry> pair in _entries)
            {
                if (pair.Value.PlayerId == playerId && pair.Value.Status == SenderIndexStatus.Live)
                {
                    return pair.Key;
                }
            }

            return null;
        }

        /// <summary>
        /// Forgets every index (room or spectator change, <c>Reconnected</c>,
        /// and the end of the connection).
        /// </summary>
        internal void Clear()
        {
            _entries.Clear();
            _retiringCount = 0;
            _sharedPlayers = false;
        }

        /// <summary>Replaces the table with a validated snapshot.</summary>
        internal void Replace(IReadOnlyList<PlayerInfo>? players)
        {
            Clear();
            int count = players?.Count ?? 0;
            for (int i = 0; i < count; i++)
            {
                PlayerInfo player = players![i];
                if (player.SenderIndex.HasValue)
                {
                    _entries[player.SenderIndex.GetValueOrDefault()] = new Entry(
                        player.Id,
                        player.Epoch,
                        SenderIndexStatus.Live
                    );
                    if (!_snapshotPlayers.Add(player.Id))
                    {
                        _sharedPlayers = true;
                    }
                }
            }

            _snapshotPlayers.Clear();
        }

        /// <summary>Checks a compact <c>PlayerJoined</c> before it is applied. Null means valid.</summary>
        internal string? ValidateJoin(in PlayerInfo player)
        {
            string? missing = RequiredIndex("PlayerJoined", player, out uint index);
            return missing ?? ValidateUnused(index, player.Id, player.Epoch);
        }

        /// <summary>
        /// Checks a compact <c>PlayerReconnected</c> before it is applied:
        /// the message names the new index, and its optional player
        /// snapshot names the same one. Null means valid.
        /// </summary>
        internal string? ValidateReconnect(
            Guid playerId,
            uint? epoch,
            uint? senderIndex,
            PlayerInfo? player
        )
        {
            if (!senderIndex.HasValue)
            {
                return "lifecycle violation: compact PlayerReconnected for "
                    + playerId
                    + " omitted its sender_index";
            }

            uint index = senderIndex.GetValueOrDefault();
            if (player.HasValue && player.GetValueOrDefault().SenderIndex != index)
            {
                uint? snapshotIndex = player.GetValueOrDefault().SenderIndex;
                return "lifecycle violation: compact PlayerReconnected for "
                    + playerId
                    + " carries sender_index "
                    + Format(index)
                    + " but its player snapshot carries "
                    + (snapshotIndex.HasValue ? Format(snapshotIndex.GetValueOrDefault()) : "None");
            }

            return ValidateUnused(index, playerId, epoch);
        }

        /// <summary>
        /// Adds a joined incarnation. An older live index of the same
        /// player is superseded, as after a reconnect.
        /// </summary>
        internal void Join(in PlayerInfo player, DeliveryAccountability accountability)
        {
            if (player.SenderIndex.HasValue)
            {
                Announce(
                    player.SenderIndex.GetValueOrDefault(),
                    player.Id,
                    player.Epoch,
                    accountability
                );
            }
        }

        /// <summary>Adds a reconnected incarnation and supersedes the old one.</summary>
        internal void Reconnect(
            Guid playerId,
            uint? epoch,
            uint? senderIndex,
            DeliveryAccountability accountability
        )
        {
            if (senderIndex.HasValue)
            {
                Announce(senderIndex.GetValueOrDefault(), playerId, epoch, accountability);
            }
        }

        /// <summary>
        /// Marks a departed incarnation. It stays resolvable while
        /// accountability still waits for its frames and gaps to cover
        /// <c>final_seq</c>.
        /// </summary>
        internal void Leave(Guid playerId, uint? epoch, DeliveryAccountability accountability)
        {
            _scratch.Clear();
            foreach (KeyValuePair<uint, Entry> pair in _entries)
            {
                if (pair.Value.IsIncarnation(playerId, epoch))
                {
                    _scratch.Add(pair.Key);
                }
            }

            for (int i = 0; i < _scratch.Count; i++)
            {
                Entry entry = _entries[_scratch[i]];
                Put(_scratch[i], entry.WithStatus(SenderIndexStatus.Departed));
            }

            Sweep(accountability);
        }

        /// <summary>
        /// Drops every entry accountability no longer needs: departed
        /// incarnations whose terminal watermark is covered, and
        /// superseded incarnations of players accountability stopped
        /// tracking.
        /// </summary>
        internal void Sweep(DeliveryAccountability accountability)
        {
            if (_retiringCount == 0)
            {
                return;
            }

            _scratch.Clear();
            foreach (KeyValuePair<uint, Entry> pair in _entries)
            {
                if (!pair.Value.IsRetainedBy(accountability))
                {
                    _scratch.Add(pair.Key);
                }
            }

            for (int i = 0; i < _scratch.Count; i++)
            {
                Remove(_scratch[i]);
            }
        }

        /// <summary>
        /// Resolves the sender of one compact frame. A known index retires
        /// every older-epoch entry of the same player, whatever its status,
        /// as the Rust SDK does: in data-lane order a frame from the new
        /// incarnation proves the old one is done. False means the
        /// index is unknown or retired (<paramref name="diagnostic"/> is
        /// the violation).
        /// </summary>
        internal bool TryResolve(
            uint index,
            DeliveryAccountability accountability,
            out Guid playerId,
            out uint? epoch,
            out string? diagnostic
        )
        {
            playerId = default;
            epoch = null;
            if (!_entries.TryGetValue(index, out Entry entry))
            {
                diagnostic =
                    "lifecycle violation: compact frame names unknown sender_index "
                    + Format(index);
                return false;
            }

            if (!entry.IsRetainedBy(accountability))
            {
                Remove(index);
                diagnostic =
                    "lifecycle violation: compact frame names retired sender_index "
                    + Format(index);
                return false;
            }

            // Only a retiring entry or a snapshot that shared a player can hold an older incarnation.
            if (entry.Epoch.HasValue && (_retiringCount > 0 || _sharedPlayers))
            {
                RetireOlder(index, entry.PlayerId, entry.Epoch.GetValueOrDefault());
            }

            playerId = entry.PlayerId;
            epoch = entry.Epoch;
            diagnostic = null;
            return true;
        }

        /// <summary>
        /// Retires a departed or superseded index once the frame just
        /// recorded made accountability stop needing it.
        /// </summary>
        internal void AfterFrame(uint index, DeliveryAccountability accountability)
        {
            if (_entries.TryGetValue(index, out Entry entry) && !entry.IsRetainedBy(accountability))
            {
                Remove(index);
            }
        }

        private static string? RequiredIndex(string source, in PlayerInfo player, out uint index)
        {
            index = player.SenderIndex.GetValueOrDefault();
            if (player.SenderIndex.HasValue)
            {
                return null;
            }

            return "lifecycle violation: compact "
                + source
                + " player "
                + player.Id
                + " omitted its sender_index";
        }

        private static string Format(uint value)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// An index is never reused while the room lives: a second
        /// announcement may only repeat the same incarnation.
        /// </summary>
        private string? ValidateUnused(uint index, Guid playerId, uint? epoch)
        {
            if (
                _entries.TryGetValue(index, out Entry entry)
                && !entry.IsIncarnation(playerId, epoch)
            )
            {
                return "lifecycle violation: compact sender_index "
                    + Format(index)
                    + " already names another incarnation";
            }

            return null;
        }

        private void Announce(
            uint index,
            Guid playerId,
            uint? epoch,
            DeliveryAccountability accountability
        )
        {
            if (
                _entries.TryGetValue(index, out Entry existing)
                && existing.IsIncarnation(playerId, epoch)
            )
            {
                // An exact repeat (a replayed or duplicate announcement).
                return;
            }

            _scratch.Clear();
            foreach (KeyValuePair<uint, Entry> pair in _entries)
            {
                if (
                    pair.Key != index
                    && pair.Value.PlayerId == playerId
                    && pair.Value.Status == SenderIndexStatus.Live
                )
                {
                    _scratch.Add(pair.Key);
                }
            }

            for (int i = 0; i < _scratch.Count; i++)
            {
                Entry entry = _entries[_scratch[i]];
                Put(_scratch[i], entry.WithStatus(SenderIndexStatus.Superseded));
            }

            MakeRoom(index, accountability);
            Put(index, new Entry(playerId, epoch, SenderIndexStatus.Live));
        }

        private void RetireOlder(uint index, Guid playerId, uint epoch)
        {
            _scratch.Clear();
            foreach (KeyValuePair<uint, Entry> pair in _entries)
            {
                if (
                    pair.Key != index
                    && pair.Value.PlayerId == playerId
                    && pair.Value.Epoch.HasValue
                    && pair.Value.Epoch.GetValueOrDefault() < epoch
                )
                {
                    _scratch.Add(pair.Key);
                }
            }

            for (int i = 0; i < _scratch.Count; i++)
            {
                Remove(_scratch[i]);
            }
        }

        /// <summary>Frees one slot for a new index when the table is full.</summary>
        private void MakeRoom(uint index, DeliveryAccountability accountability)
        {
            if (_entries.ContainsKey(index) || _entries.Count < MaxEntries)
            {
                return;
            }

            Sweep(accountability);
            if (_entries.Count < MaxEntries)
            {
                return;
            }

            if (
                TryLowestWith(SenderIndexStatus.Departed, out uint victim)
                || TryLowestWith(SenderIndexStatus.Superseded, out victim)
                || TryLowestWith(default, out victim)
            )
            {
                Remove(victim);
            }
        }

        /// <summary>
        /// Finds the lowest (oldest) index with the given status; the enum
        /// default matches any status.
        /// </summary>
        private bool TryLowestWith(SenderIndexStatus status, out uint lowest)
        {
            bool found = false;
            lowest = 0;
            foreach (KeyValuePair<uint, Entry> pair in _entries)
            {
                if (
                    (status == default || pair.Value.Status == status)
                    && (!found || pair.Key < lowest)
                )
                {
                    lowest = pair.Key;
                    found = true;
                }
            }

            return found;
        }

        private void Put(uint index, Entry entry)
        {
            if (_entries.TryGetValue(index, out Entry previous) && previous.IsRetiring)
            {
                _retiringCount--;
            }

            _entries[index] = entry;
            if (entry.IsRetiring)
            {
                _retiringCount++;
            }
        }

        private void Remove(uint index)
        {
            if (_entries.TryGetValue(index, out Entry previous))
            {
                _entries.Remove(index);
                if (previous.IsRetiring)
                {
                    _retiringCount--;
                }
            }
        }
    }
}
