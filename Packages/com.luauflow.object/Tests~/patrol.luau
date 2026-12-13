local boot = require("@luauflow/boot")
local LF = require("@luauflow/core")
local Core = require("@luauflow-gen/Core.buffer.gen")
local RT = require("@luauflow-gen/CoreRealtime.buffer.gen")
local HFSM = require("@luauflow/hfsm")
local Scheduler = require("@luauflow/scheduler")
local Wire = require("@luauflow/wire")
local Step = require("@luauflow/step")
local target, actor, cancelAt = 0, nil, 0
local function patrol(ctx, token)
    return RT.write_MoveTo(Wire.out, ctx.id, token, vector.create(2,0,0), 0.1, 1)
end
local function chase(ctx, token)
    return RT.write_MoveToEntity(Wire.out, ctx.id, token, target, 0.1, 2)
end
local function run(ctx)
    if ctx.spawnFlags == 1 then target = ctx.id return end
    actor = ctx
    assert(Scheduler.runAction(ctx, patrol, nil) == Core.ActionResult.Succeeded)
    assert(Scheduler.runAction(ctx, chase, nil) == Core.ActionResult.Succeeded)
    assert(RT.write_MoveTo(Wire.out, ctx.id, 3, vector.create(50,0,0), 0.1, 2))
    cancelAt = LF.frame() + 3
end
HFSM.register(LF.name("Agent"), HFSM.define({
    name = "Agent", initial = "Active", stateNames = { "Active" },
    states = { Active = { run = run } },
}))
Step.onPostStep(function()
    if LF.frame() == cancelAt and actor then
        assert(Core.write_CancelAction(Wire.out, actor.id, 3))
        assert(LF.requestDespawn(actor, 1))
    end
end)
return boot
