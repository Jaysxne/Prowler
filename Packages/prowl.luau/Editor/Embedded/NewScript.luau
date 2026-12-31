local NAME = {}

-- Shown in the inspector, and set per object.
NAME.Properties = {
	speed = 90,
}

-- Called once, before the first Update.
function NAME:Start()
end

-- Called every frame, with the seconds since the last one.
function NAME:Update(dt)
end

return NAME
