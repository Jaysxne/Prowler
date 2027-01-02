# Luau scripting in Prowler

Prowler runs Luau scripts beside C#, with the same engine API and no handwritten bindings. C# still works as before, and a project can mix both.

- **Good for:** player control, UI, triggers, game rules and most enemy behaviour.
- **Keep in C#:** code that makes many thousands of engine calls per frame, and networking declarations (RPCs and synced values).
- **Status:** the full test suite passes on 64-bit Windows, the only platform it has run on.

For the script API, see the [Luau package's README](../Packages/prowl.luau/README.md).

- [How it works](#how-it-works)
- [Type checker](#type-checker)
- [Performance](#performance)
- [Networking sample](#networking-sample)
- [Limitations](#limitations)

## How it works

The integration is one package, `Packages/prowl.luau`, containing the real Luau 0.712 compiler and runtime as a native library. A `.luau` file is an asset, and the **Luau Script** component runs it on an object.

```mermaid
flowchart LR
    script["Your .luau script<br/>Run by the Luau Script component"] --> package["Luau package<br/>Luau 0.712 runs the code,<br/>reflection finds C# members"]
    package <--> csharp["Public C#<br/>Engine, packages and your own classes"]
    subgraph editor["Editor only, not in built games"]
        definitions["Type definitions<br/>Rewritten when C# changes"] --> solver["Type solver<br/>Shows mistakes as warnings"]
    end
    csharp --> definitions
    script --> solver
```

The package looks up C# members in the loaded code while running, so there is no list of engine functions to maintain.

```lua
local Spinner = {}

-- Shown in the inspector, and set per object
Spinner.Properties = { speed = 90, target = GameObject, enemies = { GameObject } }

function Spinner:Start()
	self.angle = 0
end

function Spinner:Update(dt)
	self.angle += self.speed * dt
	self.Transform.LocalEulerAngles = Float3.new(0, self.angle, 0)
end

return Spinner
```

- **Lifecycle:** Prowler calls `Start`, `Update(dt)`, `FixedUpdate(dt)`, `OnCollisionBegin` and the other usual functions on the returned table.
- **Properties:** a value such as `90` starts as that, `GameObject` is an empty reference to one, and `{ GameObject }` is a list of them. Any component, asset or your own C# component works in place of `GameObject`. The Inspector only accepts that type. On `self`, a list is an ordinary table without gaps, so `for _, enemy in self.enemies do` works, and places left empty in the Inspector are skipped.
- **Engine access:** C# types are globals by name, such as `Input` and `Scene`. Make objects with `Type.new(...)`.
- **Events:** `object.Event:Connect(fn)` returns a connection with a `Disconnect()` method. Connections also end with the script.
- **Familiar Luau:** `task.wait`, `task.spawn` and `require` are available.
- **Live editing:** saving a script changes the running game and keeps what is on `self`. After C# recompiles, scripts start over.

### What happens in an engine call

Take `if Input.GetKey(KeyCode.Space) then`. In Luau, `Input` and `KeyCode` are handles, and C# keeps track of which object or type each handle means.

1. **Find the function.** Luau asks C# for `GetKey`, which comes from a cached list of that type's members.
2. **Get the argument.** `KeyCode.Space` is a second trip to C#, which returns a handle for that value.
3. **Make the call.** Calling the function crosses into C# a third time.
4. **Pick the overload.** C# converts the arguments for each version of the method and uses the closest match.
5. **Run it.** The real method runs through .NET reflection.
6. **Return the result.** Numbers and booleans become Luau values, and objects come back as handles.

A failed match or a C# exception becomes a Luau error at that line of the script, not a crash. Colon calls such as `body:AddForce(...)` combine steps 1 and 3. `Float3` maths stays inside Luau, because `Float3` is stored as Luau's built-in vector.

## Type checker

The editor checks scripts with Luau's own type solver and picks up new types without rebuilding the Luau package. It runs in the background when a script or the C# changes.

| Types | Picked up when |
| --- | --- |
| Your public C# classes | The editor recompiles your scripts |
| Packages in the project, including networking | The package is installed and compiled |
| Engine types | You rebuild the engine and open the editor |

Mistakes show as warnings in the Console and on the Luau Script component, and never stop a script running:

```
Player.luau:12: Transform has no Rotat. Did you mean Rotate?
```

Only clear mistakes show by default. The first line of a script can change that:

- `--!strict` shows everything, such as a component that could be nil.
- `--!nonstrict` uses Luau's more forgiving mode.
- `--!nocheck` turns checking off.

The solver is a second native library that only the editor loads. Built games don't include it, so it costs nothing at run time.

## Editing scripts

Luau files open in the built-in script editor, in the same tabs as C#, when it is the editor chosen for scripts. It has:

- Syntax highlighting, folding and automatic indenting.
- Mistakes underlined as you type, from the type checker, including in text you haven't saved.
- Autocomplete for the engine, your C# classes, required modules, and the script's own properties and functions. A property has its type as soon as it is written: after `target = GameObject`, `self.target` is a `GameObject`, and after `enemies = { GameObject }`, `self.enemies` is a list of them. One that only running the script can tell, such as the result of a function of yours, gets it when the script is saved. After `function Player:` it offers the functions the engine calls, such as `Update`. Choosing a method after a dot changes the dot to a colon.
- Types when you hover over a name.

While a file has a syntax error, only the syntax error is shown. Renaming and finding references are only there for C#.

### Visual Studio Code

Install the [Luau Language Server](https://marketplace.visualstudio.com/items?itemName=JohnnyMorganz.luau-lsp) extension (1.71 or later) and open the project's folder. Once a project has a Luau script, Prowler writes what the extension needs:

- `Library/Luau/prowler.d.luau` has the types of the engine, its packages and your C#. It is written again when they change, and the extension then asks to be reloaded: run **Luau: Reload Language Server**.
- `Library/Luau/prowler.plugin.luau` tells the extension what `self` is, what functions such as `Update` are given, and that `require` also looks from `Assets`.
- `.vscode/settings.json` gets the settings that point to both. Anything already in it stays as it is, and a setting of yours wins over Prowler's.

Some things are weaker there than in the built-in editor:

- Only a few kinds of mistake show unless a script starts with `--!strict`. The Console still warns of the others when you save.
- With `--!strict`, setting an enum property to a name, such as `light.BakeMode = "Realtime"`, shows as a mistake though it works. Use the enum's own value instead.
- Functions with more than six overloads don't list them, and types from the libraries under the engine aren't known.

## Performance

Luau is slower than C#, mostly because of calls into the engine, but ordinary gameplay scripts fit easily in a frame. These are small tests in an optimised build without the editor, on a Ryzen 5 5600X:

| Test | C# | Luau |
| --- | --- | --- |
| 1,000 objects rotating, per frame | 0.23 ms | 1.25 ms |
| 1,000 nearly empty `Update` functions, per frame | 0.07 ms | 0.39 ms |
| One step of a maths loop | 10 ns | 17 ns |
| Adding two `Float3` values | 3 ns | 7 ns |
| Reading `Transform.Position` | 3 ns | 343 ns |
| Calling `Input.GetKey` | 3 ns | 569 ns |

### Calling the engine from Update

Calling the engine from `Update` is fine for normal gameplay. At roughly 0.5 µs per call, 2 ms of a 16.7 ms frame (60 FPS) allows about 4,000 engine calls:

- 100 enemies making 10 calls each take about 0.5 ms.
- 1,000 enemies making 10 calls each take about 5 ms, too much for most games.

These estimates cover only the crossing from Luau. Heavy engine work, such as a raycast, adds its own time in either language.

### Keeping scripts fast

- **Reuse values.** Read an engine value once into a `local`. Each `Position` read also creates 32 bytes of garbage in C#.
- **Cache functions used every frame.** `local GetKey, Space = Input.GetKey, KeyCode.Space` leaves one crossing per call instead of three.
- **Use one C# manager for crowds.** Let C# move every object and let Luau decide. An example with 1,000 enemies took about 0.4 ms per frame without rendering, with Luau deciding twice a second.
- **Write in Luau first.** Move a script to C# only when the profiler shows it is a problem.

Generating direct calls for common members, in place of reflection, should make engine calls cheaper. That work hasn't been done.

## Networking sample

Luau can run a networked game on top of C# RPCs. The networking package generates RPC and sync code from compiled C#, so a small C# class declares those parts and Luau holds the game logic.

`ScoreBoard.cs` declares the RPCs and the synced score:

```csharp
using System;
using Prowl.Networking;
using Prowl.Runtime;

public class ScoreBoard : NetworkBehaviour
{
    private readonly SyncVar<int> _score = new(0);

    public int Score => _score.value;
    public event Action<int>? ScoreChanged;
    public event Action<string>? Announced;

    public override void OnEnable()
    {
        base.OnEnable();
        _score.onChanged += score => ScoreChanged?.Invoke(score);
    }

    // Runs on the server, whoever calls it
    [ServerRpc(requireOwnership: false)]
    public void AddPoints(int points, RPCInfo info = default)
    {
        _score.value += points;
        Announce($"player {info.sender} scored {points}");
    }

    // Runs on every client
    [ObserversRpc]
    public void Announce(string text) => Announced?.Invoke(text);
}

public static class Launch
{
    // Start one copy of the game with --server, and the others without
    public static bool IsServer => Array.IndexOf(Environment.GetCommandLineArgs(), "--server") >= 0;
}
```

`Match.luau` connects and plays:

```lua
local Match = {}

function Match:Start()
	local board = self:GetComponent(ScoreBoard)
	local network = NetworkManager.main
	local side = if Launch.IsServer then "SERVER" else "CLIENT"

	board.Announced:Connect(function(text) print(side, "heard:", text) end)
	board.ScoreChanged:Connect(function(score) print(side, "score is now", score) end)
	network.onPlayerJoined:Connect(function(player, isReconnect, asServer)
		print(side, "saw a player join:", player)
	end)

	if Launch.IsServer then
		network:StartServer()
		return
	end

	network:StartClient()
	while not board.isSpawned do task.wait() end
	print(side, "is connected, score", board.Score)

	for i = 1, 3 do
		board:AddPoints(i * 10)
		task.wait(0.3)
	end
end

return Match
```

### Setting it up

1. Add the networking package from its folder, because the Package Manager doesn't list it in this version. The source is `folder:` followed by the full path to `Packages/prowl.networking` in your clone, such as `folder:C:/Prowler/Packages/prowl.networking`.
2. Put a Network Manager with a transport in the scene, and clear its start flags for both server and client. The script starts them.
3. Put `ScoreBoard` and a Luau Script using `Match.luau` on one object.
4. Build the game, then start one copy with `--server` and another without.

### Result

A server and a client ran as two programs on one PC. The client's Luau called `AddPoints`, the C# ran on the server, and the score and announcement came back to Luau on the client:

```
CLIENT is connected, score 0
CLIENT heard: player 001 scored 10
CLIENT score is now 10
CLIENT heard: player 001 scored 20
CLIENT score is now 30
CLIENT heard: player 001 scored 30
CLIENT score is now 60
```

The test used a copy of the package's UDP transport restricted to the local PC.

## Limitations

The two limits most likely to affect a game are the cost of engine calls and having to declare networking in C#.

### Scripting

- **Networking:** RPCs and synced values can't be declared in Luau.
- **Visibility:** scripts only see public C#.
- **Structs are copied:** set the whole value, as in `transform.Position = Float3.new(1, 2, 3)`. Setting `transform.Position.X` doesn't move the object.
- **No sandbox:** scripts can reach everything the engine and your C# can, so don't run scripts you don't trust.
- **Tasks:** they keep going while a component is disabled.
- **Physics:** any Luau Script on an object makes physics track its contacts.

### Type checking

- Third-party libraries that don't use the engine can be called, but their types aren't checked.
- A field that only other scripts set should be listed in `Properties`, so the checker knows about it.
- `getscript(self, "Health")` has the type of the `Health` script when its name is written out as text. A function's parameters and what it returns have the types written in the script. Without them a parameter is `any`, and the built-in editor works out a simple return value, such as a property. A type the other script declares itself is also `any`.
- If several scripts have the same name, `getscript` offers what any of them has.
- Visual Studio Code sees the other script as it was last saved. It only looks in `Assets`, and leaves out folders with a dot in their name.

### Platforms and builds

- The Mac, Linux and Windows ARM libraries are built but have never been run.
- There is no Android library yet.
- Trimmed and Native AOT builds may lack members that only scripts use.

### Not tested yet

- Networking between two computers, or with more than one client.
- Performance in a full game, or on slower machines.
