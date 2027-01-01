-- The parts of prowl.luau that are simplest in Luau: script environments, require, tasks, and script classes.
-- Runs once per state, before the globals are frozen. The host passes in what only .NET can do.

local host = ...
local isvalid, getowner, setowner = host.isvalid, host.getowner, host.setowner
local running, create, resume, status = coroutine.running, coroutine.create, coroutine.resume, coroutine.status
local pack, unpack, insert, remove, clone, concat = table.pack, table.unpack, table.insert, table.remove, table.clone, table.concat
local rawget, rawset, type, tostring, error, pcall = rawget, rawset, type, tostring, error, pcall

local exports = {}
local globals = _G

---- Output

local function text(...)
	local parts = pack(...)
	for i = 1, parts.n do
		parts[i] = tostring(parts[i])
	end
	return concat(parts, " ", 1, parts.n)
end

function globals.print(...)
	host.print(text(...))
end

function globals.warn(...)
	host.warn(text(...))
end

---- Tasks

local now, order = 0, 0
local waiting = {} -- Entries of { thread, wake, order, owner, owned, since, arguments }
local cancelled = setmetatable({}, { __mode = "k" })

local function run(thread, ...)
	local succeeded, message = resume(thread, ...)
	if not succeeded then
		host.report(`{tostring(message)}\n{debug.traceback(thread)}`)
	end
	return thread
end

local function schedule(thread, seconds, arguments)
	local owner = getowner()
	order += 1
	insert(waiting, {
		thread = thread, wake = now + seconds, order = order, since = now,
		owner = owner, owned = owner ~= nil, arguments = arguments,
	})
	return thread
end

local function thread_of(work, name)
	if type(work) == "function" then
		return create(work)
	elseif type(work) == "thread" then
		return work
	end
	error(`task.{name} needs a function, and was given {typeof(work)}`, 3)
end

local task = {}

function task.wait(seconds)
	if not coroutine.isyieldable() then
		error("can't wait here. Start, OnEnable and the enter, exit, begin and end events can wait. Elsewhere, use task.spawn", 2)
	end
	schedule(running(), seconds or 0)
	return coroutine.yield()
end

function task.spawn(work, ...)
	return run(thread_of(work, "spawn"), ...)
end

function task.defer(work, ...)
	return schedule(thread_of(work, "defer"), 0, pack(...))
end

function task.delay(seconds, work, ...)
	return schedule(thread_of(work, "delay"), seconds, pack(...))
end

function task.cancel(thread)
	cancelled[thread] = true
	if status(thread) == "suspended" then
		coroutine.close(thread)
	end
end

globals.task = table.freeze(task)

function exports.step(seconds)
	now += seconds
	local due, rest = {}, {}
	for _, entry in waiting do
		insert(if entry.wake <= now then due else rest, entry)
	end
	waiting = rest
	table.sort(due, function(a, b)
		return if a.wake == b.wake then a.order < b.order else a.wake < b.wake
	end)

	for _, entry in due do
		local thread = entry.thread
		if cancelled[thread] or status(thread) ~= "suspended" then
			continue
		elseif entry.owned and not isvalid(entry.owner) then
			coroutine.close(thread)
			continue
		end

		setowner(entry.owner)
		if entry.arguments then
			run(thread, unpack(entry.arguments, 1, entry.arguments.n))
		else
			run(thread, now - entry.since)
		end
		setowner(nil)
	end
end

function exports.spawn(work, ...)
	run(create(work), ...)
end

---- Engine

globals.isvalid = isvalid
globals.getscript = host.getscript

function globals.import(name)
	return host.findtype(name) or error(`there is no type called {name}`, 2)
end

---- Modules

-- What every script shares, by convention. The real globals are frozen, and must not have a _G of their own: a name found
-- there is taken from there, whatever the script's environment says.
local shared = {}
globals._G = nil

local modules = {} -- By key: { state = "loading" | "loaded", value }
local dependents = {} -- By key: the set of keys that required it

local load_module

-- Stands in for a module while only a script's declarations are read, usable as a base class or a table of values.
local function stand_in(stub)
	return setmetatable({}, {
		__index = function() return stub end,
		__call = function() return stub end,
	})
end

local environment_meta = {
	__index = function(environment, name)
		local found = host.findtype(name)
		if found ~= nil then
			rawset(environment, name, found)
		end
		return found
	end,
}

local function environment_for(key)
	local environment = clone(globals)
	environment._G = shared
	function environment.require(name)
		local target = host.resolve(key, name)
		if type(target) ~= "string" then
			return stand_in(target)
		end
		local set = dependents[target]
		if not set then
			set = {}
			dependents[target] = set
		end
		set[key] = true
		return load_module(target)
	end
	return setmetatable(environment, environment_meta)
end

function load_module(key)
	local module = modules[key]
	if module then
		if module.state == "loading" then
			error("scripts require each other in a circle", 3)
		end
		return module.value
	end

	module = { state = "loading" }
	modules[key] = module
	local succeeded, value = pcall(function()
		return host.load(key, environment_for(key))()
	end)
	if not succeeded then
		modules[key] = nil
		error(value, 0)
	end
	module.value = value
	module.state = "loaded"
	return value
end

-- Runs a changed module again, with everything that required it. Returns their keys, or fails with the old ones kept.
function exports.reload(key)
	local affected, list = {}, {}
	local function visit(name)
		if affected[name] or not modules[name] then return end
		affected[name] = modules[name]
		insert(list, name)
		for dependent in dependents[name] or {} do
			visit(dependent)
		end
	end
	visit(key)

	for name in affected do
		modules[name] = nil
	end
	for _, name in list do
		local succeeded, message = pcall(load_module, name)
		if not succeeded then
			for old, module in affected do
				modules[old] = module
			end
			error(message, 0)
		end
	end
	return list
end

---- Script classes

local function class_of(key)
	local class = load_module(key)
	if type(class) ~= "table" then
		error("a script on an object has to return a table, with its functions in it", 0)
	end
	return class
end

exports.class = class_of

function exports.module(key)
	return load_module(key)
end

function exports.properties(class)
	local properties = class.Properties
	return if type(properties) == "table" then properties else nil
end

function exports.method(class, name)
	local method = class[name]
	return if type(method) == "function" then method else nil
end

local passes = setmetatable({}, {
	__index = function(self, name)
		local result = if type(name) == "string" then host.passes(name) else 0
		rawset(self, name, result)
		return result
	end,
})

local metas = setmetatable({}, { __mode = "k" })

-- self looks a name up in the script's own table, then its class, then the component it is.
local function meta_of(class)
	local meta = metas[class]
	if not meta then
		meta = {
			__index = function(self, name)
				local value = class[name]
				if value == nil and passes[name] > 0 then
					return rawget(self, "Component")[name]
				end
				return value
			end,
			__newindex = function(self, name, value)
				if passes[name] == 2 then
					rawget(self, "Component")[name] = value
				else
					rawset(self, name, value)
				end
			end,
			__tostring = function(self)
				return tostring(rawget(self, "Component"))
			end,
		}
		metas[class] = meta
	end
	return meta
end

local function copy(value)
	if type(value) == "table" and getmetatable(value) == nil then
		local result = {}
		for key, item in value do
			result[key] = copy(item)
		end
		return result
	elseif type(value) == "userdata" then
		return host.copy(value)
	end
	return value
end

local function is_type(value)
	return type(value) == "userdata" and host.istype(value)
end

-- The type in a table with nothing else, as in `{ GameObject }`: what a list holds.
local function item_type(value)
	if type(value) ~= "table" or getmetatable(value) ~= nil then return nil end
	local item = rawget(value, 1)
	return if type(item) == "userdata" and host.isobjecttype(item) and next(value, (next(value))) == nil then item else nil
end

function exports.item(properties, name)
	return item_type(properties[name])
end

local function add_properties(self, class)
	for name, value in exports.properties(class) or {} do
		-- A type says what the property holds, and there is none of it until one is picked.
		if rawget(self, name) == nil and not is_type(value) then
			rawset(self, name, if item_type(value) then {} else copy(value))
		end
	end
end

function exports.instance(class, component)
	local self = { Component = component }
	add_properties(self, class)
	return setmetatable(self, meta_of(class))
end

function exports.rebind(self, class)
	add_properties(self, class)
	setmetatable(self, meta_of(class))
end

return exports
