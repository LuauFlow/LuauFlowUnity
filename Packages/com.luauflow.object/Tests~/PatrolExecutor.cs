// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.Collections.Generic;
using LuauFlow.Runtime;
using LuauFlow.Protocol.Core;
using LuauFlow.Protocol.CoreRealtime;
using LuauFlow.Object;
using LuauFlow.Unity.Object;
using UnityEngine;

public sealed class PatrolExecutor : MonoBehaviour, ILuauFlowIntentExecutor
{
    public Transform Target;
    public int Moves, Receipts, Stops, Unbinds, Patrols, Chases;
    private LuauFlowActionTicket _ticket;
    private Vector3 _goal;
    private bool _following;
    public void GetSupportedIntents(List<ushort> ids)
    { ids.Add(MoveTo.MessageId); ids.Add(MoveToEntity.MessageId); }
    public bool Execute(ulong handle, ILuauFlowObjectBinding binding, in LfMessageView msg, in LuauFlowActionTicket ticket, bool hasTicket)
    {
        if (!hasTicket || !ticket.IsValid || ticket.Handle != handle || ticket.Token != (uint)Moves + 1 ||
            Moves >= 3 || msg.MessageId != (Moves == 1 ? MoveToEntity.MessageId : MoveTo.MessageId))
            throw new InvalidOperationException("Unexpected command sequence or ticket");
        _following = msg.MessageId == MoveToEntity.MessageId;
        if (_following)
        {
            if (Target == null || msg.PayloadTarget.Raw != Target.GetComponent<LuauFlowAgent>().Handle.Raw) return false;
        }
        else
        {
            if (!MoveTo.TryRead(msg.Payload, out var move)) return false;
            _goal = new Vector3(move.Goal.X,move.Goal.Y,move.Goal.Z);
        }
        ++Moves;
        _ticket = ticket;
        return true;
    }
    private void FixedUpdate()
    {
        if (!_ticket.IsValid) return;
        if (_following) _goal = Target.position;
        transform.position = Vector3.MoveTowards(transform.position,_goal,6 * Time.fixedDeltaTime);
        if ((transform.position - _goal).sqrMagnitude > .001f) return;
        LuauFlowAgent.Complete(_ticket,ActionResult.Succeeded);
        _ticket = default;
        if (_following) ++Chases; else ++Patrols;
        ++Receipts;
    }
    public void CancelAction(ulong h, ILuauFlowObjectBinding binding, uint token)
    {
        if (_ticket.Token == token) { _ticket = default; ++Stops; }
    }
    public void OnEntityUnbinding(ulong h, ILuauFlowObjectBinding binding) { ++Unbinds; _ticket = default; }
    public void HandleRequestDespawn(ulong h, ILuauFlowObjectBinding binding, byte reason) => gameObject.SetActive(false);
}
