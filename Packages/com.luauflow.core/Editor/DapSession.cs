// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.Collections.Generic;
using System.IO;
using LuauFlow.Runtime;

namespace LuauFlow.Unity.Core.Editor
{
    // Called by the Editor owner between frames. Socket I/O and the choice of
    // world belong to the listener. Only the world's original driver can resume.
    internal sealed class DapSession : IDisposable
    {
        private readonly LuauFlowWorldContext _world;
        private readonly LuauFlowRuntime _runtime;
        private readonly ulong _generation;
        private readonly Action<string> _send;
        private readonly Func<string,string> _toModule, _toFile;
        private int _sequence, _lineOffset, _firstColumn;
        private bool _initialized, _attached, _configured, _disposed;
        private LfDebugStop _stop;

        // Native frame indices start again at one at every stop. Never expose
        // those indices, or recycle a public handle on a subsequent connection.
        private static int _lastHandle;
        private readonly Dictionary<int, int> _frames = new();
        private readonly Dictionary<(int, LfDebugScope), int> _scopes = new();
        private readonly Dictionary<int, Reference> _references = new();
        private LfDebugFrame[] _stack;
        private int[] _frameHandles;

        private sealed class Reference
        {
            internal int Frame, Table;
            internal LfDebugScope Scope;
            internal LfDebugVariable[] Values;
            internal int[] Children;
        }

        internal DapSession(LuauFlowWorldContext world, Action<string> send,
            Func<string,string> toModule, Func<string,string> toFile)
        {
            _world = world;
            _runtime = world.Current ?? throw new InvalidOperationException("Missing LuauFlow runtime");
            _generation = _runtime.RuntimeId;
            _send = send;
            _toModule = toModule;
            _toFile = toFile;
        }

        private bool Current => _world.Current == _runtime && _runtime.RuntimeId == _generation;
        internal bool Attached => _attached && Current && _runtime.DebuggerAttached;

        private static void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }

        internal bool Handle(string json)
        {
            if (_disposed) return false;
            int seq = 0;
            string command = "";
            string payload;
            bool continued = false;
            var response = new DapJson { ["seq"] = ++_sequence, ["type"] = "response" };
            try
            {
                var request = DapJson.Parse(json);
                seq = request.Get("seq", -1);
                command = request.Get("command", "");
                Require(request.Get<string>("type") == "request" && seq >= 0 && command.Length > 0 &&
                    command.Length <= 128, "Malformed DAP request");
                response["request_seq"] = seq;
                response["command"] = command;
                response["body"] = Dispatch(command, request.Get<DapJson>("arguments") ?? new DapJson(), out continued);
                response["success"] = true;
                payload = response.Encode();
            }
            catch (Exception error) when (error is FormatException or ArgumentException or InvalidOperationException or IOException)
            {
                response["request_seq"] = seq;
                response["command"] = command.Length <= 128 ? command : "";
                response.Remove("body");
                response["success"] = false;
                response["message"] = error.Message.Length <= 512 ? error.Message : "Invalid DAP request";
                _send(response.Encode());
                return true;
            }
            _send(payload);
            if (command == "attach") Emit("initialized", new DapJson());
            if (continued) Emit("continued", new DapJson { ["threadId"] = 1, ["allThreadsContinued"] = true });
            return !_disposed;
        }

        private void Emit(string name, DapJson body) => _send(new DapJson
        {
            ["seq"] = ++_sequence, ["type"] = "event", ["event"] = name, ["body"] = body
        }.Encode());

        private DapJson Dispatch(string command, DapJson args, out bool continued)
        {
            continued = false;
            if (command == "disconnect")
            {
                Dispose();
                return new DapJson();
            }
            if (command == "initialize")
            {
                Require(!_initialized, "DAP already initialized");
                Require(args.Get("pathFormat", "path") == "path", "LuauFlow requires native file paths");
                _lineOffset = args.Get("linesStartAt1", true) ? 0 : 1;
                _firstColumn = args.Get("columnsStartAt1", true) ? 1 : 0;
                _initialized = true;
                return new DapJson
                {
                    ["supportsConfigurationDoneRequest"] = true, ["supportsConditionalBreakpoints"] = true,
                    ["supportsDelayedStackTraceLoading"] = true
                };
            }
            Require(_initialized && Current, "Initialize a session for the active LuauFlow world first");
            if (command == "attach")
            {
                if (args.TryGetValue("runtimeKey", out var key))
                    Require((key is int n && n == _world.RuntimeKey) || (key is uint u && u == _world.RuntimeKey),
                        "Runtime key does not match the selected world");
                Require(!_attached && !_runtime.DebuggerAttached && _runtime.SetDebuggerAttached(true),
                    "Cannot attach to this LuauFlow runtime");
                _attached = true;
                return new DapJson();
            }
            Require(Attached, "Attach to the selected LuauFlow world first");
            Require(args.Get("threadId", 1) == 1, "Unknown LuauFlow thread");
            switch (command)
            {
                case "configurationDone":
                    _configured = true;
                    return new DapJson();
                case "setExceptionBreakpoints":
                    Require((args.Get<List<object>>("filters")?.Count ?? 0) == 0 &&
                        (args.Get<List<object>>("filterOptions")?.Count ?? 0) == 0 &&
                        (args.Get<List<object>>("exceptionOptions")?.Count ?? 0) == 0,
                        "Exception breakpoints are unsupported");
                    return new DapJson { ["breakpoints"] = Array.Empty<DapJson>() };
                case "setBreakpoints": return SetBreakpoints(args);
                case "threads":
                    return new DapJson
                    {
                        ["threads"] = new[] { new DapJson { ["id"] = 1, ["name"] = "LuauFlow " + _world.RuntimeKey } }
                    };
                case "pause":
                    Require(!_world.DebugResumePending &&
                        (_runtime.TryGetDebugStop(out _) || _runtime.RequestDebugPause()), "Cannot request a pause");
                    return new DapJson();
                case "stackTrace": RequireStop(); return StackTrace(args);
                case "scopes": RequireStop(); return Scopes(args);
                case "variables": RequireStop(); return Variables(args);
                case "continue":
                case "next":
                case "stepIn":
                case "stepOut":
                    RequireStop();
                    var mode = command switch
                    {
                        "next" => LfDebugResumeMode.StepOver,
                        "stepIn" => LfDebugResumeMode.StepInto,
                        "stepOut" => LfDebugResumeMode.StepOut,
                        _ => LfDebugResumeMode.Continue
                    };
                    Require(_world.RequestDebugResume(_stop, mode), "LuauFlow driver rejected continuation");
                    ForgetStop();
                    continued = true;
                    return new DapJson { ["allThreadsContinued"] = true };
                default: throw new InvalidOperationException("Unsupported DAP command " + command);
            }
        }

        private DapJson SetBreakpoints(DapJson args)
        {
            string path = args.Get<DapJson>("source")?.Get<string>("path");
            Require(!string.IsNullOrEmpty(path) && path.IndexOf('\0') < 0, "Missing or invalid source path");
            string module = _toModule(path);
            var requested = args.Get<List<object>>("breakpoints");
            bool legacy = requested == null;
            requested ??= args.Get<List<object>>("lines") ?? new List<object>();
            Require(requested.Count <= 1024, "Too many breakpoints for one source");
            var points = new LfDebugBreakpoint[requested.Count];
            var lines = new int[requested.Count];
            for (int i = 0; i < points.Length; ++i)
            {
                var entry = requested[i] as DapJson;
                Require(legacy ? requested[i] is int : entry != null, "Malformed source breakpoint");
                int line = lines[i] = legacy ? (int)requested[i] : entry.Get("line", -1);
                string condition = entry?.Get<string>("condition");
                bool valid = line >= 1 - _lineOffset && line < int.MaxValue &&
                    string.IsNullOrEmpty(entry?.Get<string>("logMessage")) &&
                    string.IsNullOrEmpty(entry?.Get<string>("hitCondition")) &&
                    (condition == null || condition.IndexOf('\0') < 0);
                points[i] = valid ? new LfDebugBreakpoint(line + _lineOffset, condition) : default;
            }
            // The VM retains accepted requests by module and reinstalls them on
            // the replacement closure when a hot reload commits.
            bool mapped = !string.IsNullOrEmpty(module);
            if (mapped) Require(_runtime.SetDebugBreakpoints(module, points), "Cannot update LuauFlow breakpoints");
            var result = new DapJson[points.Length];
            for (int i = 0; i < points.Length; ++i)
            {
                bool verified = mapped && points[i].Accepted && points[i].ResolvedLine > 0;
                result[i] = new DapJson { ["verified"] = verified };
                if (verified) result[i]["line"] = points[i].ResolvedLine - _lineOffset;
                else
                {
                    if (lines[i] >= 1 - _lineOffset) result[i]["line"] = lines[i];
                    result[i]["message"] = !mapped ? "Source is outside the selected script roots" :
                        points[i].Accepted ? "Waiting for executable source at this line" :
                        "Invalid line or condition. Use a local or upvalue field and a literal comparison.";
                }
            }
            return new DapJson { ["breakpoints"] = result };
        }

        internal void Poll()
        {
            if (!Attached || !_configured || _world.DebugResumePending || !_runtime.TryGetDebugStop(out var active))
            {
                if (_stop.PauseId != 0) ForgetStop();
                return;
            }
            if (_stop.PauseId == active.PauseId) return;
            ForgetStop();
            _stop = active;
            string reason = active.Reason switch
            {
                LfDebugStopReason.Breakpoint => "breakpoint",
                LfDebugStopReason.Step => "step",
                _ => "pause"
            };
            Emit("stopped", new DapJson { ["reason"] = reason, ["threadId"] = 1, ["allThreadsStopped"] = true });
        }

        private void RequireStop() => Require(_stop.PauseId != 0 && !_world.DebugResumePending &&
            _runtime.TryGetDebugStop(out var active) && active.PauseId == _stop.PauseId,
            "No active LuauFlow stop");

        private static int NewHandle()
        {
            Require(_lastHandle < int.MaxValue, "DAP reference space exhausted");
            return ++_lastHandle;
        }

        private static (int First, int End) Page(int total, int start, int count)
        {
            Require(start >= 0 && count >= 0, "Invalid DAP page");
            start = Math.Min(start, total);
            return (start, count == 0 ? total : start + Math.Min(total - start, count));
        }

        private DapJson StackTrace(DapJson args)
        {
            if (_stack == null)
            {
                Require(_runtime.TryGetDebugStack(_stop, out var stack), "Cannot read the LuauFlow stack");
                _stack = stack;
                _frameHandles = new int[stack.Length];
            }
            var (first, end) = Page(_stack.Length, args.Get<int>("startFrame"), args.Get<int>("levels"));
            var result = new DapJson[end - first];
            for (int i = first; i < end; ++i)
            {
                var frame = _stack[i];
                if (_frameHandles[i] == 0)
                {
                    _frameHandles[i] = NewHandle();
                    _frames.Add(_frameHandles[i], frame.Id);
                }
                string path = _toFile(frame.Source);
                var source = new DapJson { ["name"] = Path.GetFileName(path ?? frame.Source) };
                if (!string.IsNullOrEmpty(path)) source["path"] = path;
                result[i - first] = new DapJson
                {
                    ["id"] = _frameHandles[i], ["name"] = frame.Name, ["source"] = source,
                    ["line"] = frame.Line - _lineOffset, ["column"] = _firstColumn
                };
            }
            return new DapJson { ["stackFrames"] = result, ["totalFrames"] = _stack.Length };
        }

        private int AddReference(Reference reference)
        {
            int handle = NewHandle();
            _references.Add(handle, reference);
            return handle;
        }

        private DapJson Scopes(DapJson args)
        {
            Require(_frames.TryGetValue(args.Get<int>("frameId"), out int frame), "Invalid or expired frame id");
            DapJson Scope(LfDebugScope scope)
            {
                if (!_scopes.TryGetValue((frame, scope), out int id))
                {
                    id = AddReference(new Reference { Frame = frame, Scope = scope });
                    _scopes.Add((frame, scope), id);
                }
                return new DapJson { ["name"] = scope.ToString(), ["variablesReference"] = id, ["expensive"] = false };
            }
            return new DapJson { ["scopes"] = new[] { Scope(LfDebugScope.Locals), Scope(LfDebugScope.Upvalues) } };
        }

        private DapJson Variables(DapJson args)
        {
            Require(_references.TryGetValue(args.Get<int>("variablesReference"), out var reference),
                "Invalid or expired variable reference");
            // Re-reading a native table creates new Lua registry references.
            // Cache one read for pagination and repeated expansion at this stop.
            if (reference.Values == null)
            {
                LfDebugVariable[] values;
                bool ok = reference.Table != 0 ? _runtime.TryGetDebugTable(_stop, reference.Table, out values) :
                    _runtime.TryGetDebugVariables(_stop, reference.Frame, reference.Scope, out values);
                Require(ok, "Cannot read LuauFlow variables");
                reference.Values = values;
                reference.Children = new int[values.Length];
            }
            var (first, end) = Page(reference.Values.Length, args.Get<int>("start"), args.Get<int>("count"));
            var result = new DapJson[end - first];
            for (int i = first; i < end; ++i)
            {
                var item = reference.Values[i];
                if (item.TableId > 0 && reference.Children[i] == 0)
                    reference.Children[i] = AddReference(new Reference { Table = item.TableId });
                result[i - first] = new DapJson
                {
                    ["name"] = item.Name, ["type"] = item.Type, ["value"] = item.Value,
                    ["variablesReference"] = reference.Children[i]
                };
            }
            return new DapJson { ["variables"] = result };
        }

        private void ForgetStop()
        {
            _stop = default;
            _stack = null;
            _frameHandles = null;
            _frames.Clear();
            _scopes.Clear();
            _references.Clear();
        }

        internal bool TryDetach()
        {
            if (_disposed) return true;
            if (Attached && !_runtime.SetDebuggerAttached(false)) return false;
            _disposed = true;
            ForgetStop();
            _attached = false;
            return true;
        }

        public void Dispose()
        {
            if (!TryDetach()) throw new InvalidOperationException("LuauFlow is busy. Retry detach at the next safe point.");
        }
    }
}
