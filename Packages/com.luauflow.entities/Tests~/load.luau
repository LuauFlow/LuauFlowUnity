local boot = require("@luauflow/boot")
local LF = require("@luauflow/core")
local HFSM = require("@luauflow/hfsm")
local Scheduler = require("@luauflow/scheduler")
local Wire = require("@luauflow/wire")
local RT = require("@luauflow-gen/CoreRealtime.buffer.gen")
local Core = require("@luauflow-gen/Core.buffer.gen")
local function emit(ctx, token)
    return RT.write_MoveTo(Wire.out, ctx.id, token, vector.create(1,0,0), 0.1, 1)
end
local function run(ctx)
    if ctx.spawnFlags == 0 then return end
    while true do
        local result = Scheduler.runAction(ctx, emit, nil)
        assert(result == Core.ActionResult.Succeeded)
    end
end
HFSM.register(LF.name("Agent"), HFSM.define({
    name = "Agent", initial = "Active", stateNames = { "Active" },
    states = { Active = { run = run } },
}))
return boot
