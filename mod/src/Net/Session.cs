using System;
using System.Collections.Generic;
using DelusionMP.Core;
using DelusionMP.Game;
using DelusionMP.Sync;

namespace DelusionMP.Net
{
    public enum SessionRole { None, Host, Client }

    /// <summary>
    /// Transport abstraction. Two implementations are planned:
    ///   * SteamTransport - SteamNetworkingMessages through the game's own steam_api64
    ///     (the game already links Facepunch.Steamworks, so no extra app id is needed);
    ///   * LoopbackTransport - two processes on one PC, for the test harness.
    /// </summary>
    public interface ITransport
    {
        bool IsOpen { get; }
        void Open();
        void Close();
        void Send(byte[] datagram);
        /// <summary>Returns the next datagram, or null when the queue is empty.</summary>
        byte[] Poll();
    }

    /// <summary>
    /// Session: handshake, reliability, dispatch.
    ///
    /// Reliability is a simple sequence + ack_bits scheme, mirroring DollsMP
    /// (crates/dollsmp-core/src/protocol.rs). Reliable packets are retransmitted until
    /// acked; unreliable packets (transforms) are dropped rather than delaying the next
    /// frame.
    /// </summary>
    public sealed class Session
    {
        private static Session _instance;
        public static Session Instance => _instance ??= new Session();

        public SessionRole Role { get; private set; } = SessionRole.None;
        public ITransport Transport { get; set; }

        private ushort _nextSeq;
        private ushort _lastSeenSeq;
        private bool _seenAny;
        private uint _ackBits;

        // Reliable-ordered channel: exactly-once, in-order delivery on top of the
        // ack/retransmit layer. Without it a retransmitted packet is applied once per copy
        // (forwarded damage would multiply) and an old copy can overwrite a newer state.
        private ushort _relOut;
        private ushort _relIn;
        private readonly Dictionary<ushort, (PacketKind kind, byte[] payload)> _relBuffer =
            new Dictionary<ushort, (PacketKind, byte[])>();

        // Session epoch: a random id the client picks per process. The host resets the
        // reliable channel only when it changes (a new or restarted client).
        // A new value every time this client starts a fresh channel (process start or after a
        // lost connection), so the host always treats a rejoin as a fresh join and both sides
        // restart their reliable sequence numbers together.
        private uint _localNonce = (uint)new Random().Next() | 1u;
        private static readonly Random _rng = new Random();
        private float _nextRejoinHint;
        private uint _peerNonce;

        // Reliable packets awaiting an ack, keyed by their current datagram sequence. A
        // retransmit is re-stamped with a fresh sequence (and the current ack state), so it
        // always lands inside the receiver's 32-packet ack window; relSeq lets the peer's
        // cumulative RelAck release it too.
        private readonly Dictionary<ushort, (byte[] data, float lastSent, int tries, ushort relSeq)> _pending =
            new Dictionary<ushort, (byte[], float, int, ushort)>();
        private ushort _peerRelAck;          // last cumulative ack processed (this channel)
        private int _retransmits, _relAckReleased, _deliverFaults;

        /// <summary>Channel epoch both ends agree on: the client's nonce.</summary>
        private ushort ChannelEpoch => (ushort)(Role == SessionRole.Host ? _peerNonce : _localNonce);

        public string NetStats =>
            $"pending={_pending.Count} relOut={_relOut} relIn={_relIn} relBuffer={_relBuffer.Count} " +
            $"reassembly={_reassembly.Count} retransmits={_retransmits} relAckReleased={_relAckReleased} " +
            $"deliverFaults={_deliverFaults} simDropped={SimDropped} handshake={_handshakeComplete}";

        // ---------------- test-only network simulation (rig) ----------------
        /// <summary>Drop the next N outgoing datagrams of SimDropKind (any kind when null).</summary>
        public static int SimDropNext;
        public static PacketKind? SimDropKind;
        /// <summary>Random outgoing loss, 0..1 (applies to retransmits too).</summary>
        public static float SimLoss;
        public static int SimDropped;
        private static readonly Random _simRng = new Random();

        private void TransportSend(byte[] dg, PacketKind kind)
        {
            if (SimDropNext > 0 && (SimDropKind == null || SimDropKind == kind)) { SimDropNext--; SimDropped++; return; }
            if (SimLoss > 0f && _simRng.NextDouble() < SimLoss) { SimDropped++; return; }
            Transport.Send(dg);
        }
        private readonly EventJournal _journal = new EventJournal();

        private bool _handshakeComplete;
        private float _lastSnapshotAt;
        private string _peerTableHash = "";

        public bool Connected => _handshakeComplete && Transport != null && Transport.IsOpen;

        // ---------------- lifecycle ----------------

        public void Host(ITransport t)
        {
            Transport = t;
            Transport.Open();
            Role = SessionRole.Host;
            Log.Info("hosting");
        }

        public void Join(ITransport t)
        {
            Transport = t;
            Transport.Open();
            Role = SessionRole.Client;
            SendHello();
            Log.Info("joining");
        }

        public void Close()
        {
            try { SendReliable(PacketKind.Bye, Array.Empty<byte>()); } catch { }
            Transport?.Close();
            // A rejoin is a new channel. With the old epoch, a host that missed the Bye would
            // take the next Hello for a repeat and keep its old reliable sequence numbers.
            if (Role == SessionRole.Client) _localNonce = (uint)_rng.Next() | 1u;
            Role = SessionRole.None;
            _handshakeComplete = false;
            ResetReliable();
            PlayerSync.DestroyPuppet();
        }

        // ---------------- handshake ----------------

        /// <summary>Client: announce ourselves. Unreliable - Bootstrap repeats it each
        /// second until a Welcome arrives, so queuing reliable copies would replay stale
        /// handshakes after the connection is up.</summary>
        public void SendHello()
        {
            var w = new Writer();
            w.U16(Proto.Version);
            w.Str(PluginInfo.Version);
            w.Str(BuildInfo.GameAssemblyHash);
            w.Str(ObjectRegistry.Instance.TableHash());
            w.I32((int)_localNonce);
            SendRaw(PacketKind.Hello, w.ToArray(), reliable: false);
        }

        private void ResetReliable()
        {
            _pending.Clear();
            _relBuffer.Clear();
            _reassembly.Clear();
            _relOut = 0;
            _relIn = 0;
            _peerRelAck = 0;
            // The ack window belongs to the channel too: a restarted peer's sequence numbers
            // start anywhere, and a stale "newest seen" would leave them unacked for ~32k packets.
            _seenAny = false;
            _lastSeenSeq = 0;
            _ackBits = 0;
            // Anything held for "once we are in the world" came over the old channel.
            _deferredFacts = null;
            _snapshotDeferred = false;
            FactSync.DropDeferredRequests();
            _mismatchStreak = 0;
            _mismatchBackoff = 5f;
        }

        private void OnHello(byte[] payload)
        {
            var r = new Reader(payload);
            ushort ver = r.U16();
            string modVer = r.Str();
            string build = r.Str();
            string table = r.Str();
            uint nonce = r.Remaining >= 4 ? (uint)r.I32() : 0u;

            if (ver != Proto.Version)
            {
                Fail($"protocol mismatch: partner {ver}, us {Proto.Version}");
                return;
            }
            if (modVer != PluginInfo.Version)
            {
                Fail($"mod version mismatch: partner {modVer}, us {PluginInfo.Version}");
                return;
            }
            if (build != BuildInfo.GameAssemblyHash)
            {
                Fail("game build mismatch - both players must run the same game version");
                return;
            }
            if (Role == SessionRole.Host)
            {
                _peerTableHash = table;
                bool fresh = !_handshakeComplete || nonce != _peerNonce;
                var w = new Writer();
                w.U16(Proto.Version);
                w.Str(PluginInfo.Version);
                w.Str(build);
                w.Str(ObjectRegistry.Instance.TableHash());
                w.U8(1); // accepted
                w.I32((int)nonce);
                SendRaw(PacketKind.Welcome, w.ToArray(), reliable: false);
                if (!fresh) return;   // a repeated Hello from the same client process

                // New (or restarted) client: start a clean reliable channel and give it the
                // whole world.
                _peerNonce = nonce;
                ResetReliable();
                _handshakeComplete = true;
                _lastHeardAt = UnityEngine.Time.realtimeSinceStartup;
                Log.Info($"client joined (epoch {nonce:X8})");
                WorldEventsSync.OnSessionStart(isHost: true);
                CutsceneSync.OnSessionStart(isHost: true);
                ScriptedScenesSync.OnSessionStart(isHost: true);
                SendWorldSnapshot();
                WorldMirror.ForceSnapshot();
            }
        }

        private void OnWelcome(byte[] payload)
        {
            var r = new Reader(payload);
            r.U16(); r.Str(); r.Str(); r.Str();
            byte accepted = r.U8();
            uint echo = r.Remaining >= 4 ? (uint)r.I32() : 0u;
            if (accepted == 0) { Fail("host refused the connection"); return; }
            if (_handshakeComplete) return;               // repeated Welcome
            if (echo != 0 && echo != _localNonce) return; // meant for a previous process
            ResetReliable();
            _handshakeComplete = true;
            _lastHeardAt = UnityEngine.Time.realtimeSinceStartup;
            WorldMirror.OnClientConnected();
            WorldEventsSync.OnSessionStart();
            CutsceneSync.OnSessionStart();
            ScriptedScenesSync.OnSessionStart();
            WorldEventsSync.SendJoinState();
            Log.Info("connected to host");
        }

        private float _lastFailNote = -100f;

        private void Fail(string reason)
        {
            Log.Error("connection refused: " + reason);
            // Otherwise the player only sees that nothing happens.
            if (UnityEngine.Time.realtimeSinceStartup - _lastFailNote > 15f)
            {
                _lastFailNote = UnityEngine.Time.realtimeSinceStartup;
                try { UI.CoopNotifications.Show("Co-op: " + reason + ". Both players need the same DelusionMP package.", UI.ToastKind.Error, 7.5f); } catch { }
                try { global::DelusionNote.Instance?.StartNewNote(null, "Co-op: " + reason + ". Both players need the same DelusionMP package.", false); } catch { }
            }
            if (Role == SessionRole.Host)
            {
                // A mismatched client must not end the hosted session: refuse it (so it
                // shows the reason) and keep accepting.
                var w = new Writer();
                w.U16(Proto.Version).Str(PluginInfo.Version).Str(BuildInfo.GameAssemblyHash).Str("");
                w.U8(0); // refused
                w.I32(0);
                SendRaw(PacketKind.Welcome, w.ToArray(), reliable: false);
                return;
            }
            Close();
        }

        // ---------------- sending ----------------

        public void SendReliable(PacketKind kind, byte[] payload) =>
            SendRaw(kind, payload, reliable: true);

        public void SendUnreliable(PacketKind kind, byte[] payload) =>
            SendRaw(kind, payload, reliable: false);

        private void SendRaw(PacketKind kind, byte[] payload, bool reliable)
        {
            if (Transport == null || !Transport.IsOpen) return;
            if (payload.Length > Proto.MaxPayload)
            {
                Log.Warn($"dropping oversized {kind} ({payload.Length} B)");
                return;
            }
            if (reliable)
            {
                // Nothing reliable flows before the handshake: there is no peer channel
                // yet, and queued packets would replay into the next session.
                if (!_handshakeComplete) return;
                var framed = new byte[payload.Length + 2];
                framed[0] = (byte)_relOut; framed[1] = (byte)(_relOut >> 8);
                _relOut++;
                Buffer.BlockCopy(payload, 0, framed, 2, payload.Length);
                payload = framed;
            }

            ushort relSeq = reliable ? (ushort)(_relOut - 1) : (ushort)0;
            ushort seq = _nextSeq++;
            byte flags = reliable ? Proto.FlagReliable : (byte)0;
            if (_handshakeComplete) flags |= Proto.FlagRelAck;
            var h = new Header
            {
                Version = Proto.Version,
                Kind = kind,
                Flags = flags,
                Seq = seq,
                Ack = _lastSeenSeq,
                AckBits = _ackBits,
                PayloadLen = (ushort)payload.Length,
                RelAck = _relIn,
                Epoch = ChannelEpoch,
            };
            var dg = new byte[Proto.HeaderLen + payload.Length];
            var hb = h.Encode();
            Buffer.BlockCopy(hb, 0, dg, 0, Proto.HeaderLen);
            Buffer.BlockCopy(payload, 0, dg, Proto.HeaderLen, payload.Length);
            TransportSend(dg, kind);

            if (reliable) _pending[seq] = (dg, UnityEngine.Time.realtimeSinceStartup, 1, relSeq);
        }

        // ---------------- receiving ----------------


        // Peer loss: nothing heard (pings run at 1 Hz) for this long means the other game is
        // gone. The session drops back to "not connected": a client then re-announces itself
        // every second (Bootstrap) and rejoins a restarted host with a full host-truth sync;
        // a host accepts the returning client as a fresh join.
        private const float PeerTimeout = 20f;
        private float _lastHeardAt;

        /// <summary>Forget the channel. A client also takes a new epoch so its next Hello is a
        /// fresh join on the host.</summary>
        private void DropChannel()
        {
            _handshakeComplete = false;
            ResetReliable();
            if (Role == SessionRole.Client) _localNonce = (uint)_rng.Next() | 1u;
        }

        private void CheckPeerLost()
        {
            if (!_handshakeComplete) return;
            if (UnityEngine.Time.realtimeSinceStartup - _lastHeardAt < PeerTimeout) return;
            Log.Warn($"peer lost (nothing heard for {PeerTimeout:F0} s) - waiting for it to come back");
            DropChannel();
        }

        public void Pump()
        {
            if (Transport == null || !Transport.IsOpen) return;
            if (_deferredFacts != null && Role == SessionRole.Client && GameRefs.InWorld)
            {
                var f = _deferredFacts; _deferredFacts = null;
                FactSync.ApplySnapshot(f);
            }
            if (_snapshotDeferred && _handshakeComplete && Role == SessionRole.Host && GameRefs.InWorld)
            {
                SendWorldSnapshot();
                WorldMirror.ForceSnapshot();
            }
            // Drain everything that arrived. A fixed per-frame cap (it was 64) falls behind at
            // low frame rates (background windows, slow machines) and the backlog turns into
            // seconds of latency for every stream.
            for (int i = 0; i < 8192; i++)
            {
                var dg = Transport.Poll();
                if (dg == null) break;
                try { Handle(dg); }
                catch (Exception e) { Log.Warn("net: datagram handling failed: " + e.Message); }
                if (Transport == null || !Transport.IsOpen) return;   // a handler closed the session
            }
            // After the drain: a long local stall (loading) queued the peer's packets; they
            // prove it is alive, so checking before reading them dropped healthy channels.
            CheckPeerLost();
            SweepReassembly();
            RetransmitTick();
        }

        private float _lastVersionNote = -100f;

        /// <summary>A peer on another wire version cannot even be parsed past the version
        /// field; tell the player instead of failing silently.</summary>
        private bool CheckWireVersion(byte[] dg)
        {
            if (dg.Length < 7) return false;
            for (int i = 0; i < 4; i++) if (dg[i] != Proto.Magic[i]) return false;
            ushort ver = (ushort)(dg[4] | (dg[5] << 8));
            if (ver == Proto.Version) return true;
            var kind = (PacketKind)dg[6];
            float now = UnityEngine.Time.realtimeSinceStartup;
            if ((kind == PacketKind.Hello || kind == PacketKind.Welcome) && now - _lastVersionNote > 15f)
            {
                _lastVersionNote = now;
                string msg = $"Co-op: your partner runs a different DelusionMP version (protocol {ver}, ours {Proto.Version}). Both players need the same DelusionMP package.";
                Log.Error(msg);
                try { UI.CoopNotifications.Show(msg, UI.ToastKind.Error, 7.5f); } catch { }
            }
            return false;
        }

        private void Handle(byte[] datagram)
        {
            if (!CheckWireVersion(datagram)) return;
            if (!Header.TryDecode(datagram, out var h))
            {
                Log.Debug("malformed datagram");
                return;
            }
            _lastHeardAt = UnityEngine.Time.realtimeSinceStartup;

            // One side dropped the channel but the other still sends on it: sequence numbers
            // no longer line up and everything would be discarded silently. The host tells
            // such a client to rejoin; the client drops its channel and says Hello again.
            if (h.Kind == PacketKind.Rejoin)
            {
                if (Role == SessionRole.Client && _handshakeComplete)
                {
                    Log.Warn("host asked us to rejoin (it had dropped the session)");
                    DropChannel();
                }
                return;
            }
            if (Role == SessionRole.Host && !_handshakeComplete && h.Kind != PacketKind.Hello
                && UnityEngine.Time.realtimeSinceStartup >= _nextRejoinHint)
            {
                _nextRejoinHint = UnityEngine.Time.realtimeSinceStartup + 1f;
                SendRaw(PacketKind.Rejoin, Array.Empty<byte>(), reliable: false);
            }

            bool reliable = h.HasFlag(Proto.FlagReliable);
            // Reliable packets are neither acked nor kept before our channel is up: acking
            // one we then drop (a Welcome lost or overtaken by the snapshot behind it) told
            // the sender it was delivered, and the ordered channel waited for it forever.
            // Unacked, it is retransmitted until the handshake completes.
            if (reliable && !_handshakeComplete) return;

            // ack bookkeeping (16-bit sequence, wrap-aware)
            short d = (short)(h.Seq - _lastSeenSeq);
            if (!_seenAny || d > 0)
            {
                int shift = _seenAny ? d : 32;
                _ackBits = shift >= 32 ? 1u : (_ackBits << shift) | 1u;
                _lastSeenSeq = h.Seq;
                _seenAny = true;
            }
            else
            {
                int back = -d;
                if (back < 32) _ackBits |= 1u << back;
            }
            // The peer acks its newest sequence plus a 32-packet history bitfield.
            if (h.AckBits != 0)
                for (int i = 0; i < 32; i++)
                    if ((h.AckBits & (1u << i)) != 0) _pending.Remove((ushort)(h.Ack - i));
            // Cumulative ack of the ordered channel: releases everything the peer delivered,
            // however far it fell outside the 32-packet window (bursts, stalls, lost acks).
            if (h.HasFlag(Proto.FlagRelAck) && _handshakeComplete && h.Epoch == ChannelEpoch)
                ReleaseThrough(h.RelAck);

            var payload = new byte[h.PayloadLen];
            Buffer.BlockCopy(datagram, Proto.HeaderLen, payload, 0, h.PayloadLen);

            if (!reliable)
            {
                SafeDeliver(h.Kind, payload);
                return;
            }

            if (payload.Length < 2) return;
            ushort rs = (ushort)(payload[0] | (payload[1] << 8));
            var body = new byte[payload.Length - 2];
            Buffer.BlockCopy(payload, 2, body, 0, body.Length);

            short ahead = (short)(rs - _relIn);
            if (ahead < 0) return;                       // duplicate of something delivered
            if (ahead > 0)
            {
                if (ahead < 4096 && !_relBuffer.ContainsKey(rs)) _relBuffer[rs] = (h.Kind, body);
                return;                                  // wait for the gap to fill
            }
            _relIn++;
            SafeDeliver(h.Kind, body);
            while (_handshakeComplete && _relBuffer.TryGetValue(_relIn, out var next))
            {
                _relBuffer.Remove(_relIn);
                _relIn++;
                SafeDeliver(next.kind, next.payload);
            }
        }

        /// <summary>The ordered sequence is already consumed when a handler runs: a handler
        /// that throws must not abort the drain (the buffered packets behind it would never
        /// be delivered, though the peer was told they were).</summary>
        private void SafeDeliver(PacketKind kind, byte[] payload)
        {
            try { Deliver(kind, payload); }
            catch (Exception e)
            {
                _deliverFaults++;
                Log.Warn($"net: {kind} handler failed: {e.GetType().Name}: {e.Message}");
            }
        }

        private void ReleaseThrough(ushort relAck)
        {
            if (relAck == _peerRelAck) return;
            // Never beyond what we have sent (a stale ack from an older channel).
            if ((short)(relAck - _relOut) > 0) return;
            if ((short)(relAck - _peerRelAck) < 0) return;   // older than one already processed
            _peerRelAck = relAck;
            List<ushort> done = null;
            foreach (var kv in _pending)
                if ((short)(kv.Value.relSeq - relAck) < 0) (done ??= new List<ushort>()).Add(kv.Key);
            if (done == null) return;
            foreach (var k in done) _pending.Remove(k);
            _relAckReleased += done.Count;
        }

        private void Deliver(PacketKind kind, byte[] payload)
        {
            if (kind == PacketKind.Fragment) { OnFragment(payload); return; }
            Dispatch(kind, payload);
        }

        private void Dispatch(PacketKind kind, byte[] payload)
        {
            switch (kind)
            {
                case PacketKind.Hello: OnHello(payload); break;
                case PacketKind.Welcome: OnWelcome(payload); break;
                case PacketKind.Ping: SendRaw(PacketKind.Pong, payload, false); ReplyPing(payload); break;
                // A Pong echoes our own ping (our own fingerprint): nothing to compare.
                case PacketKind.Pong: break;

                case PacketKind.FactDelta: FactSync.ApplyDelta(payload); break;
                case PacketKind.QuestState: QuestSync.Apply(payload); break;
                case PacketKind.Dialogue: DialogueSync.Apply(payload); break;
                case PacketKind.Voice: VoiceSync.Receive(payload); break;
                case PacketKind.Chat: VoiceSync.ReceiveChat(payload); break;
                case PacketKind.Rules: RulesSync.Apply(payload); break;
                case PacketKind.PlayerLoadout: PlayerSync.ApplyLook(payload); break;
                case PacketKind.CoopDeath: CoopDeath.Apply(payload); break;
                case PacketKind.FactoryState: FactorySync.Apply(payload); break;
                case PacketKind.JoinTruth: if (Role == SessionRole.Client) JoinSync.Apply(payload); break;
                case PacketKind.Airship: AirshipSync.Apply(payload); break;
                case PacketKind.AirshipState: AirshipSync.ApplyState(payload); break;
                case PacketKind.Cutscene: CutsceneSync.Apply(payload); break;
                case PacketKind.WorldAction: WorldEventsSync.Apply(payload); break;
                case PacketKind.ObjectState: WorldMirror.Apply(payload); break;
                case PacketKind.WorldEvent: WorldMirror.ApplyTyped(payload); break;
                // Client-originated: the host applies (making it canonical). Only a host
                // accepts these - a client never takes world authority from its peer.
                case PacketKind.ObjectRequest: if (Role == SessionRole.Host) WorldMirror.Apply(payload); break;
                case PacketKind.WorldEventRequest: if (Role == SessionRole.Host) WorldMirror.ApplyTyped(payload); break;
                case PacketKind.FactRequest: if (Role == SessionRole.Host) FactSync.ApplyRequest(payload); break;
                case PacketKind.CombatEvent: EnemySync.ApplyCombat(payload); break;
                case PacketKind.Projectile: ProjectileSync.Apply(payload); break;
                case PacketKind.EnemyState: EnemySync.Apply(payload); break;
                case PacketKind.SummonState: SummonSync.Apply(payload); break;
                case PacketKind.SummonAnim: SummonSync.ApplyAnim(payload); break;
                case PacketKind.PlayerState: PlayerSync.Apply(payload); break;
                case PacketKind.PlayerAction: PlayerSync.ApplyAction(payload); break;
                case PacketKind.ScriptedScene: ScriptedScenesSync.Apply(payload); break;
                case PacketKind.ClockState: ClockSync.Apply(payload); break;
                case PacketKind.Snapshot: ApplySnapshot(payload); break;
                case PacketKind.ResyncRequest: OnResyncRequest(payload); break;
                case PacketKind.DesyncReport: OnDesyncReport(payload); break;
                case PacketKind.Bye:
                    Log.Info("peer left");
                    // A leaving client must not end the hosted session: forget its channel
                    // and keep accepting (it, or someone else, may join again).
                    if (Role == SessionRole.Host) { DropChannel(); PlayerSync.DestroyPuppet(); }
                    else Close();
                    break;
                default: Log.Debug($"unhandled {kind}"); break;
            }
        }

        // ---------------- fragmentation ----------------
        //
        // A full fact map (54 bools + 19 ints at a save's start, more later) does not fit a
        // single datagram. Reliable-ordered fragments keep the late-join / drift-repair path
        // working; each fragment carries (id, index, total, inner kind).

        private sealed class Reassembly
        {
            public PacketKind Kind;
            public int Total;
            public byte[][] Parts;
            public int Have;
            public float LastAt;
        }

        private readonly Dictionary<ushort, Reassembly> _reassembly =
            new Dictionary<ushort, Reassembly>();
        private ushort _nextFragId = 1;

        public void SendReliableLarge(PacketKind kind, byte[] payload) => SendFragmented(kind, payload);

        private float _nextReassemblySweep;

        private void SweepReassembly()
        {
            if (_reassembly.Count == 0) return;
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < _nextReassemblySweep) return;
            _nextReassemblySweep = now + 5f;
            List<ushort> dead = null;
            foreach (var kv in _reassembly) if (now - kv.Value.LastAt > 120f) (dead ??= new List<ushort>()).Add(kv.Key);
            if (dead != null) foreach (var k in dead) { _reassembly.Remove(k); Log.Warn($"net: fragment set {k} abandoned (idle 120 s)"); }
        }

        /// <summary>Reliable send of any size: split into Fragment packets past one datagram.</summary>
        internal void SendFragmented(PacketKind kind, byte[] payload)
        {
            const int chunk = Proto.MaxPayload - 8;
            int total = (payload.Length + chunk - 1) / chunk;
            if (total <= 1)
            {
                SendReliable(kind, payload);
                return;
            }
            if (total > 255) { Log.Error($"fragment: payload {payload.Length}B needs {total} parts"); return; }

            ushort id = _nextFragId++;
            for (int i = 0; i < total; i++)
            {
                int off = i * chunk;
                int len = Math.Min(chunk, payload.Length - off);
                var w = new Writer();
                w.U16(id).U8((byte)i).U8((byte)total).U8((byte)kind);
                w.Bytes(new ArraySegment<byte>(payload, off, len).ToArray());
                SendReliable(PacketKind.Fragment, w.ToArray());
            }
        }

        private void OnFragment(byte[] payload)
        {
            var r = new Reader(payload);
            ushort id = r.U16();
            int index = r.U8();
            int total = r.U8();
            var inner = (PacketKind)r.U8();
            var part = r.Bytes(r.Remaining);

            if (total == 0 || index >= total) return;
            if (!_reassembly.TryGetValue(id, out var re))
            {
                re = new Reassembly
                {
                    Kind = inner,
                    Total = total,
                    Parts = new byte[total][],
                };
                _reassembly[id] = re;
            }
            if (re.Total != total || index >= re.Parts.Length) return;
            re.LastAt = UnityEngine.Time.realtimeSinceStartup;
            if (re.Parts[index] == null) { re.Parts[index] = part; re.Have++; }
            // The ordered channel delivers every part eventually, however slowly: a partial
            // is never dropped for its age (that lost the parts already received and left the
            // rest to start an orphan). Idle partials are swept in Pump.
            if (re.Have < re.Total) return;

            int size = 0;
            foreach (var p in re.Parts) size += p?.Length ?? 0;
            var full = new byte[size];
            int at = 0;
            foreach (var p in re.Parts)
            {
                if (p == null) { _reassembly.Remove(id); return; }
                Buffer.BlockCopy(p, 0, full, at, p.Length);
                at += p.Length;
            }
            _reassembly.Remove(id);
            Dispatch(re.Kind, full);
        }

        private void ReplyPing(byte[] payload)
        {
            // ping payload carries the sender's fact fingerprint; mismatch triggers a
            // targeted resync instead of letting drift surface as a stuck quest.
            if (payload.Length < 8) return;
            try
            {
                var r = new Reader(payload);
                uint sentAt = (uint)r.I32();
                string fp = r.Str();
                if (Role != SessionRole.Host || string.IsNullOrEmpty(fp) || !GameRefs.InWorld) return;
                if (fp == FactSync.Fingerprint())
                {
                    _mismatchStreak = 0;
                    _mismatchBackoff = 5f;
                    return;
                }
                // One mismatch is usually a fact change still in flight (the ping overtook the
                // delta): act on a second one in a row. Only the fact map is repaired here -
                // the full join (world table, scripted-scene replay, region reload) is for
                // joins and explicit resyncs, not drift every few seconds. A mismatch that the
                // repair cannot clear (a key one side treats as personal) backs off to a
                // minute instead of re-sending every 5 s.
                if (++_mismatchStreak < 2) return;
                float now2 = UnityEngine.Time.realtimeSinceStartup;
                if (now2 - _lastSnapshotAt < _mismatchBackoff) return;
                _lastSnapshotAt = now2;
                Log.Warn($"fact fingerprint mismatch - sending fact snapshot (next repair no sooner than {Math.Min(_mismatchBackoff * 2f, 60f):F0} s)");
                _mismatchBackoff = Math.Min(_mismatchBackoff * 2f, 60f);
                SendFactSnapshot();
            }
            catch { }
        }

        // ---------------- snapshots ----------------

        private bool _snapshotDeferred;
        private byte[] _deferredFacts;

        private void SendWorldSnapshot()
        {
            // The host's world is the truth only once it is loaded: a host still at the menu
            // would otherwise send the menu's empty story and the client would adopt it.
            if (!GameRefs.InWorld)
            {
                if (!_snapshotDeferred) Log.Info("world snapshot deferred until the host is in the world");
                _snapshotDeferred = true;
                return;
            }
            _snapshotDeferred = false;
            var (bools, ints, bytes) = SendFactSnapshotCore();

            SendFragmented(PacketKind.QuestState, QuestSync.CaptureJournal());
            ClockSync.ForceResend();   // the clock is sent on change only; a joiner needs it now
            WorldEventsSync.SendJoinState();
            CutsceneSync.SendJoinState();
            ScriptedScenesSync.SendJoinState();
            JoinSync.SendHostTruth(this);
            RulesSync.Send(this);
            Log.Info($"world snapshot sent: {bools} bools, {ints} ints ({bytes} B)");
        }

        private int _mismatchStreak;
        private float _mismatchBackoff = 5f;

        /// <summary>Host: drift repair - the shared fact map only.</summary>
        private void SendFactSnapshot()
        {
            if (!GameRefs.InWorld) return;
            var (bools, ints, bytes) = SendFactSnapshotCore();
            Log.Info($"fact snapshot sent: {bools} bools, {ints} ints ({bytes} B)");
        }

        private (int bools, int ints, int bytes) SendFactSnapshotCore()
        {
            var (bools, ints) = FactSync.CaptureShared();
            var w = new Writer();
            w.U8(0); // snapshot section: facts
            w.U16((ushort)Math.Min(bools.Count, ushort.MaxValue));
            foreach (var kv in bools) w.Str(kv.Key).Bool(kv.Value);
            w.U16((ushort)Math.Min(ints.Count, ushort.MaxValue));
            foreach (var kv in ints) w.Str(kv.Key).I32(kv.Value);
            SendFragmented(PacketKind.Snapshot, w.ToArray());
            return (bools.Count, ints.Count, w.Length);
        }

        private void ApplySnapshot(byte[] payload)
        {
            if (payload.Length == 0) return;
            var r = new Reader(payload);
            byte section = r.U8();
            if (section == 0)
            {
                // re-frame for FactSync.ApplySnapshot (it expects the fact section only)
                var body = new byte[payload.Length - 1];
                Buffer.BlockCopy(payload, 1, body, 0, body.Length);
                // Loading a save replaces the fact map: apply the host's story once we are in
                // the world, not to the menu's map.
                if (!GameRefs.InWorld) { _deferredFacts = body; return; }
                FactSync.ApplySnapshot(body);
            }
        }

        private void OnResyncRequest(byte[] payload)
        {
            if (Role != SessionRole.Host) return;
            if (payload.Length > 0 && payload[0] == 1)
            {
                WorldMirror.OnMirrorResyncRequest();   // objects only (region streamed in)
                return;
            }
            SendWorldSnapshot();
        }

        /// <summary>Host: push the full fact map + journal + world mirror to the peer.</summary>
        public void Resync()
        {
            if (Role != SessionRole.Host) return;
            _lastSnapshotAt = UnityEngine.Time.realtimeSinceStartup;
            SendWorldSnapshot();
            WorldMirror.ForceSnapshot();
        }

        private void OnDesyncReport(byte[] payload)
        {
            if (Role != SessionRole.Host) return;
            Log.Warn("client reported desync - resending snapshot");
            SendWorldSnapshot();
        }

        // ---------------- reliability ----------------

        private void RetransmitTick()
        {
            if (_pending.Count == 0) return;
            float now = UnityEngine.Time.realtimeSinceStartup;
            List<ushort> due = null;
            foreach (var kv in _pending)
            {
                var e = kv.Value;
                // Back off to 1 s, but never give up while the session lives: the ordered
                // channel stalls behind a lost packet, so dropping one would freeze sync.
                // The first retry waits a little longer than one round trip.
                if (now - e.lastSent < Math.Min(1f, Math.Max(0.25f, 0.1f * e.tries))) continue;
                (due ??= new List<ushort>()).Add(kv.Key);
            }
            if (due == null) return;
            // Oldest ordered sequence first: the receiver's channel waits on the lowest gap.
            ushort relOut = _relOut;
            due.Sort((a, b) => ((ushort)(_pending[a].relSeq - relOut)).CompareTo((ushort)(_pending[b].relSeq - relOut)));
            int budget = 256;   // bound one frame's burst; the rest goes next frame
            foreach (var k in due)
            {
                if (budget-- <= 0) break;
                var e = _pending[k];
                _pending.Remove(k);
                // Re-stamp: a fresh sequence lands inside the peer's ack window (the original
                // one may be far behind its newest), and the ack fields carry our current view.
                var dg = (byte[])e.data.Clone();   // the old copy may still sit in a send queue
                ushort seq = _nextSeq++;
                byte flags = (byte)(dg[7] | Proto.FlagRetransmit);
                if (_handshakeComplete) flags |= Proto.FlagRelAck;
                dg[7] = flags;
                dg[8] = (byte)seq; dg[9] = (byte)(seq >> 8);
                dg[10] = (byte)_lastSeenSeq; dg[11] = (byte)(_lastSeenSeq >> 8);
                dg[12] = (byte)_ackBits; dg[13] = (byte)(_ackBits >> 8); dg[14] = (byte)(_ackBits >> 16); dg[15] = (byte)(_ackBits >> 24);
                dg[18] = (byte)_relIn; dg[19] = (byte)(_relIn >> 8);
                ushort ep = ChannelEpoch;
                dg[20] = (byte)ep; dg[21] = (byte)(ep >> 8);
                TransportSend(dg, (PacketKind)dg[6]);
                _pending[seq] = (dg, now, e.tries + 1, e.relSeq);
                _retransmits++;
            }
        }

        public void PingTick()
        {
            var w = new Writer();
            w.I32((int)UnityEngine.Time.realtimeSinceStartup);
            w.Str(GameRefs.InWorld ? FactSync.Fingerprint() : "");
            SendUnreliable(PacketKind.Ping, w.ToArray());
        }
    }

    public static class PluginInfo
    {
        public const string Version = "0.3.6";
    }

    /// <summary>
    /// Game build identity. The handshake refuses to connect when these differ: a build
    /// mismatch produces a desync that is indistinguishable from a game bug.
    /// </summary>
    public static class BuildInfo
    {
        /// <summary>SHA-256 of GameAssembly.dll, computed at load.</summary>
        public static string GameAssemblyHash = "";

        /// <summary>Short 8-char uppercase hex build ID derived from DelusionMP.dll's SHA-256.</summary>
        public static string ModBuildId = "00000000";

        public static void Compute()
        {
            try
            {
                var path = System.IO.Path.Combine(
                    UnityEngine.Application.dataPath, "..", "GameAssembly.dll");
                using var sha = System.Security.Cryptography.SHA256.Create();
                using var fs = System.IO.File.OpenRead(path);
                GameAssemblyHash = Convert.ToHexString(sha.ComputeHash(fs));
                Log.Info("GameAssembly SHA-256 " + GameAssemblyHash);
            }
            catch (Exception e)
            {
                Log.Warn("could not hash GameAssembly.dll: " + e.Message);
                GameAssemblyHash = "unknown";
            }

            try
            {
                var dllPath = typeof(BuildInfo).Assembly.Location;
                if (!string.IsNullOrEmpty(dllPath) && System.IO.File.Exists(dllPath))
                {
                    using var sha = System.Security.Cryptography.SHA256.Create();
                    using var fs = System.IO.File.OpenRead(dllPath);
                    ModBuildId = Convert.ToHexString(sha.ComputeHash(fs)).Substring(0, 8);
                }
                else if (GameAssemblyHash.Length >= 8)
                {
                    ModBuildId = GameAssemblyHash.Substring(0, 8);
                }
                Log.Info($"DelusionMP v{PluginInfo.Version} -- build {ModBuildId}");
            }
            catch (Exception e)
            {
                Log.Warn("could not hash DelusionMP.dll: " + e.Message);
            }
        }
    }
}



