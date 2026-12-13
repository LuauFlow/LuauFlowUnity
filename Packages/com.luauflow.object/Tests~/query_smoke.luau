local boot = require("@luauflow/boot")
local LF = require("@luauflow/core")
local Step = require("@luauflow/step")
Step.onPostStep(function()
    assert(LF.query.playerSample(42, true, vector.create(1,2,3)) == nil)
end)
return boot
