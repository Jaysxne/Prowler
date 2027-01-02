# Luau

[Luau](https://luau.org) scripting beside C#. A `.luau` file is an asset, and the **Luau Script** component runs it on an
object. Scripts use the same engine API as C#, and can use a project's own C# classes.

`Prowl.Runtime` bundles it.

## A script

Create one with **Create > Luau Script**, then add a Luau Script component and drop the file on it.

```lua
local Spinner = {}

-- Shown in the inspector, and set per object. A type on its own is an empty reference to one, and a type in braces a
-- list of them.
Spinner.Properties = {
	speed = 90,
	color = Color.new(1, 0, 0, 1),
	target = GameObject,
	enemies = { GameObject },
}

function Spinner:Start()
	self.angle = 0
	task.wait(1)
	print("One second later", self.GameObject.Name)
end

function Spinner:Update(dt)
	self.angle += self.speed * dt
	self.Transform.LocalEulerAngles = Float3.new(0, self.angle, 0)

	if Input.GetKeyDown(KeyCode.Space) then
		self.GameObject:Dispose()
	end
end

function Spinner:OnCollisionBegin(collision)
	print("Hit something")
end

return Spinner
```

A script returns a table, and every object it is on gets its own `self`. `self.GameObject`, `self.Transform` and
`self.Component` are the engine's objects, and anything else you set on `self` is yours.

Prowl calls `OnEnable`, `Start`, `Update(dt)`, `LateUpdate(dt)`, `FixedUpdate(dt)`, `OnDisable`, `OnDispose`,
`DrawGizmos`, `OnGui`, `OnCollisionBegin/Stay/End`, `OnTriggerEnter/Stay/Exit` and `OnCharacterEnter/Stay/Exit`.

A list is an ordinary table on `self`, empty until objects are picked: `for _, enemy in self.enemies do`. Places left empty
in the inspector are skipped. From C#, set one with any array or list: `script.Set("enemies", new[] { a, b })`.

## Using the engine

- Types are globals by their name: `Input`, `Scene`, `Float3`. `import("Prowl.Runtime.Input")` picks one by its full name.
- Make objects with `Type.new(...)`. Call static methods with a dot, and an object's own with a colon.
- Subscribe to events with `object.Event:Connect(fn)`. It returns a connection with `Disconnect()`, and ends with the script.
- Lists and arrays start at 1, as in Luau.
- `isvalid(object)` tells whether an object still exists.
- `getscript(object, "Name")` is the table of another script, to call its functions and read what it set. It is nil if the
  object has no script of that name. With the name written out, autocomplete and the type checker know what the script has.

## Tasks

`task.spawn`, `task.wait`, `task.delay`, `task.defer` and `task.cancel` work as in Roblox, in scene time. `task.defer` runs
on the next frame. A callback may wait, and a script's tasks end with it.

## Modules

`require("./Other")` finds a file beside the script and `require("Folder/Other")` one from the project's root. The path must
be written out as text, so that builds know to include the file. `_G` is shared by every script in a scene.

## Editing

A saved script changes in the running game, and keeps what is on `self`. A mistake in it leaves the last good version
running. After C# recompiles, scripts start over instead.

## Type checking

The editor checks scripts with Luau's own type solver, and knows the types of the engine and of the project's public C#. It
runs when a script or the C# changes, and warns in the Console and on the Luau Script components that use it:

```
Player.luau:12: Transform has no Rotat. Did you mean Rotate?
```

A warning never stops a script from running. By default only clear mistakes are shown, such as a name that doesn't exist
or a value of the wrong type. The first line of a script can change that:

- `--!strict` shows everything the solver finds, such as a component that could be nil.
- `--!nonstrict` uses Luau's more forgiving mode.
- `--!nocheck` turns checking off.

Luau's type annotations work too, with the engine's types: `local function aim(target: GameObject, speed: number)`. What
`self` has is worked out from `Properties` and from what the script sets on it, so put a field that only other scripts set
in `Properties`.

## From C#

```csharp
var script = gameObject.GetComponent<LuauScript>();
script.Set("speed", 45);
script.Call("Explode", 2.0);
```

## Limits

- Structs are copied when read, as in C#. Set the whole value: `transform.Position = Float3.new(1, 2, 3)`, rather than
  `transform.Position.X = 1`.
- It isn't a sandbox for code you don't trust. Scripts can reach everything the engine and the project's C# can.
- Trimmed and Native AOT builds may lack members that only scripts use.
- There is no Android library yet.
- Having any Luau Script on an object makes physics track its contacts.
- Tasks go on while a component is disabled.
