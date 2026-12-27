// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace LuauFlow.Unity.Core.Editor
{
    // One socket owner. The editor exchanges complete messages and connection
    // IDs with it, and never waits for a peer while driving a logical world.
    internal sealed class DapTransport : IDisposable
    {
        private const int MaxHeader = 4096, MaxPayload = 1024 * 1024;
        private const int MaxMessages = 128, MaxQueuedBytes = 4 * MaxPayload;
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private static long _nextConnection;
        private readonly Socket _listener;
        private readonly Thread _worker;
        private readonly object _gate = new();
        private readonly Queue<(long Connection, string Json, int Bytes)> _incoming = new();
        private readonly Queue<(string Json, int Bytes)> _outgoing = new();
        private int _incomingBytes, _outgoingBytes;
        private long _active, _closeRequested;
        private bool _abort;
        private volatile bool _stopping;

        internal int Port { get; }

        internal DapTransport(int port)
        {
            var endpoint = new IPEndPoint(IPAddress.Loopback, port);
            _listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                _listener.ExclusiveAddressUse = true;
                _listener.Bind(endpoint);
                _listener.Listen(1);
                _listener.Blocking = false;
                Port = ((IPEndPoint)_listener.LocalEndPoint).Port;
                _worker = new Thread(Run) { IsBackground = true, Name = "LuauFlow DAP" };
                _worker.Start();
            }
            catch
            {
                _listener.Dispose();
                throw;
            }
        }

        internal bool TryRead(out long connection, out string json)
        {
            lock (_gate)
            {
                if (_incoming.Count == 0)
                {
                    connection = 0;
                    json = null;
                    return false;
                }
                var message = _incoming.Dequeue();
                _incomingBytes -= message.Bytes;
                connection = message.Connection;
                json = message.Json; // null is an ordered disconnect notification
                return true;
            }
        }

        internal bool Send(long connection, string json)
        {
            if (connection <= 0 || string.IsNullOrEmpty(json) || json.Length > MaxPayload) return false;
            int bytes;
            try { bytes = Utf8.GetByteCount(json); }
            catch (EncoderFallbackException) { return false; }
            lock (_gate)
            {
                if (_stopping || connection != _active || _closeRequested != 0 || _abort) return false;
                if (bytes > MaxPayload || _outgoing.Count >= MaxMessages || bytes > MaxQueuedBytes - _outgoingBytes)
                {
                    _abort = true;
                    return false;
                }
                _outgoing.Enqueue((json, bytes));
                _outgoingBytes += bytes;
                return true;
            }
        }

        internal void CloseClient(long connection)
        {
            lock (_gate)
            {
                if (connection <= 0 || connection != _active || _closeRequested != 0) return;
                _closeRequested = Stopwatch.GetTimestamp();
                // No request after disconnect should reattach this session.
                int count = _incoming.Count;
                while (count-- > 0)
                {
                    var message = _incoming.Dequeue();
                    if (message.Connection == connection) _incomingBytes -= message.Bytes;
                    else _incoming.Enqueue(message);
                }
            }
        }

        private bool Publish(string json, int bytes)
        {
            lock (_gate)
            {
                if (_stopping || _abort) return false;
                if (_closeRequested != 0) return true;
                // Always reserve a slot for this client's disconnect event.
                if (_incoming.Count >= MaxMessages - 1 || bytes > MaxQueuedBytes - _incomingBytes) return false;
                _incoming.Enqueue((_active, json, bytes));
                _incomingBytes += bytes;
                return true;
            }
        }

        private void Run()
        {
            while (!_stopping)
            {
                bool full;
                lock (_gate) full = _incoming.Count >= MaxMessages - 1;
                if (full) { Thread.Sleep(5); continue; }
                Socket socket;
                try
                {
                    if (!_listener.Poll(10000, SelectMode.SelectRead)) continue;
                    socket = _listener.Accept();
                }
                catch (SocketException) { Thread.Sleep(5); continue; }

                using (socket)
                {
                    lock (_gate)
                    {
                        _active = Interlocked.Increment(ref _nextConnection);
                        _closeRequested = 0;
                        _abort = false;
                    }
                    try
                    {
                        socket.Blocking = false;
                        socket.NoDelay = true;
                        Serve(socket);
                    }
                    catch (SocketException) { }
                    catch (DecoderFallbackException) { }
                    finally
                    {
                        lock (_gate)
                        {
                            if (!_stopping) _incoming.Enqueue((_active, null, 0));
                            _active = 0;
                            _outgoing.Clear();
                            _outgoingBytes = 0;
                        }
                    }
                }
            }
        }

        private static byte[] Frame(string json, int bytes)
        {
            var header = "Content-Length: " + bytes.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n";
            var packet = new byte[header.Length + bytes];
            Encoding.ASCII.GetBytes(header, 0, header.Length, packet, 0);
            Utf8.GetBytes(json, 0, json.Length, packet, header.Length);
            return packet;
        }

        private static bool Expired(long started, int seconds) =>
            started != 0 && Stopwatch.GetTimestamp() - started > seconds * Stopwatch.Frequency;

        private void Serve(Socket socket)
        {
            var reader = new Reader();
            var input = new byte[8192];
            byte[] packet = null;
            int offset = 0;
            long sending = 0;
            while (!_stopping)
            {
                (string Json, int Bytes) next = default;
                long closing;
                lock (_gate)
                {
                    if (_abort) return;
                    closing = _closeRequested;
                    if (packet == null && _outgoing.Count != 0)
                    {
                        next = _outgoing.Dequeue();
                        _outgoingBytes -= next.Bytes;
                    }
                }
                if (next.Json != null)
                {
                    packet = Frame(next.Json, next.Bytes);
                    sending = Stopwatch.GetTimestamp();
                    offset = 0;
                }
                if (closing != 0 && packet == null)
                {
                    socket.Shutdown(SocketShutdown.Send);
                    return;
                }
                if (Expired(closing, 2) || Expired(sending, 10)) return;
                bool wrote = false;
                if (packet != null && socket.Poll(0, SelectMode.SelectWrite))
                {
                    int sent = socket.Send(packet, offset, packet.Length - offset, SocketFlags.None, out var error);
                    if (error == SocketError.Success && sent > 0)
                    {
                        wrote = true;
                        offset += sent;
                        if (offset == packet.Length) { packet = null; sending = 0; }
                    }
                    else if (error != SocketError.WouldBlock) return;
                }
                if (closing != 0)
                {
                    if (!wrote) socket.Poll(5000, SelectMode.SelectWrite);
                    continue;
                }
                if (Expired(reader.Started, 10)) return;
                if (!socket.Poll(wrote ? 0 : 5000, SelectMode.SelectRead)) continue;
                int read = socket.Receive(input, 0, input.Length, SocketFlags.None, out var status);
                if (status == SocketError.WouldBlock) continue;
                if (status != SocketError.Success || read <= 0 || !reader.Feed(this, input, read)) return;
            }
        }

        private sealed class Reader
        {
            private readonly byte[] _header = new byte[MaxHeader];
            private byte[] _body;
            private int _used;
            // Bound the initial handshake and incomplete packets. An attached
            // debugger between messages may stay idle for as long as necessary.
            internal long Started = Stopwatch.GetTimestamp();

            internal bool Feed(DapTransport owner, byte[] input, int count)
            {
                int cursor = 0;
                while (cursor < count)
                {
                    if (_body == null)
                    {
                        if (Started == 0) Started = Stopwatch.GetTimestamp();
                        byte b = input[cursor++];
                        if (b > 126 || (b < 32 && b != '\r' && b != '\n' && b != '\t')) return false;
                        if ((b == '\n') != (_used != 0 && _header[_used - 1] == '\r')) return false;
                        _header[_used++] = b;
                        if (_used < 4 || b != '\n' || _header[_used - 3] != '\n' || _header[_used - 4] != '\r')
                        {
                            if (_used == MaxHeader) return false;
                            continue;
                        }
                        int length = ContentLength(Encoding.ASCII.GetString(_header, 0, _used - 4));
                        if (length <= 0) return false;
                        _body = new byte[length];
                        _used = 0;
                    }
                    int copied = Math.Min(count - cursor, _body.Length - _used);
                    Buffer.BlockCopy(input, cursor, _body, _used, copied);
                    cursor += copied;
                    _used += copied;
                    if (_used != _body.Length) continue;
                    if (!owner.Publish(Utf8.GetString(_body), _used)) return false;
                    _body = null;
                    _used = 0;
                    Started = 0;
                }
                return true;
            }

            private static int ContentLength(string header)
            {
                int length = 0;
                foreach (var line in header.Split(new[] { "\r\n" }, StringSplitOptions.None))
                {
                    int colon = line.IndexOf(':');
                    if (colon <= 0) return -1;
                    var key = line.Substring(0, colon);
                    if (key.IndexOf(' ') >= 0 || key.IndexOf('\t') >= 0) return -1;
                    if (!key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                    if (length != 0 || !int.TryParse(line.Substring(colon + 1).Trim(), NumberStyles.None,
                        CultureInfo.InvariantCulture, out length) || length <= 0 || length > MaxPayload) return -1;
                }
                return length;
            }
        }

        public void Dispose()
        {
            if (_stopping) return;
            _stopping = true;
            // Both sockets are nonblocking and Poll is bounded. Join before
            // returning so no worker survives an editor script-domain reload.
            _worker.Join();
            _listener.Dispose();
            lock (_gate)
            {
                _incoming.Clear();
                _outgoing.Clear();
                _incomingBytes = _outgoingBytes = 0;
            }
        }
    }
}
