-- Written by Prowler, which replaces it. Tells the Luau Language Server what Prowl does with a script: what `self` is, what
-- the functions it calls are given, that `require` also looks from the Assets folder, and what `getscript` gives.

local Callbacks: { [string]: string } = {--[[callbacks]]}
local Members: { [string]: boolean } = {--[[members]]}
local Types: { [string]: boolean } = {--[[types]]}

local Name = "[%a_][%w_]*"

-- The same text with comments and what strings hold blanked out, so that words in them aren't taken for code.
local function codeOf(source: string): string
	local parts = {}
	local at, kept = 1, 1
	local function blank(from: number, to: number)
		table.insert(parts, string.sub(source, kept, from - 1))
		table.insert(parts, (string.gsub(string.sub(source, from, to), "[^\n]", " ")))
		kept = to + 1
	end
	while true do
		local start = string.find(source, "[%-\"'`%[]", at)
		if not start then break end
		local c = string.sub(source, start, start)
		local isComment = string.sub(source, start, start + 1) == "--"
		local open = if isComment then start + 2 else start
		local _, last, level = string.find(source, "^%[(=*)%[", open)
		if last and (isComment or c == "[") then
			local _, close = string.find(source, "]" .. level .. "]", last + 1, true)
			at = (close or #source) + 1
			blank(start, at - 1)
		elseif isComment then
			at = string.find(source, "\n", start, true) or #source + 1
			blank(start, at - 1)
		elseif c == "-" or c == "[" then
			at = start + 1
		else
			at = start + 1
			while at <= #source do
				local now = string.sub(source, at, at)
				if now == "\\" then at += 1
				elseif now == c or (now == "\n" and c ~= "`") then break end
				at += 1
			end
			blank(start + 1, math.min(at, #source + 1) - 1)
			at += 1
		end
	end
	table.insert(parts, string.sub(source, kept))
	return table.concat(parts)
end

-- The type of a property, from the value it starts with.
local function typeOf(value: string, code: string): string
	if string.find(value, "^%-?[%d%.]") then return "number" end
	if string.find(value, "^[\"'`%[]") then return "string" end
	if value == "true" or value == "false" then return "boolean" end
	local item = string.match(value, "^{%s*(" .. Name .. ")%s*[,;]?%s*}$")
	if item then return if Types[item] and typeOf(item, code) == item then `\{ {item} \}` else "any" end
	local first = string.match(value, "^" .. Name)
	if not first or not Types[first] or string.find(code, "local%s+" .. first .. "%f[^%w_]") then return "any" end
	if first == value then return first end
	return if string.find(value, "^[%w_%.%(%), %-]+$") then `typeof({value})` else "any"
end

-- Each `key = value` of the table that opens at a place, or nil if it has anything else.
local function entriesOf(source: string, code: string, open: number): { { key: string, value: string } }
	local found = {}
	local depth, from = 0, open + 1
	for at = open, #code do
		local c = string.sub(code, at, at)
		local isEnd = c == "}" and depth == 1
		if isEnd or (depth == 1 and (c == "," or c == ";")) then
			local key, start = string.match(string.sub(code, from, at - 1), "^%s*(" .. Name .. ")%s*=()")
			if key then
				local value = string.match(string.sub(source, from + start - 1, at - 1), "^%s*(.-)%s*$")
				table.insert(found, { key = key, value = value })
			end
			from = at + 1
		end
		if isEnd then break end
		if c == "{" or c == "(" then depth += 1 elseif c == "}" or c == ")" then depth -= 1 end
	end
	return found
end

-- Where a script is under the Assets folder, as `../` for each folder it is in.
local function toAssets(path: string): string?
	local inside = string.match(string.gsub(path, "\\", "/"), "^.*/Assets/(.*)$")
	return inside and string.rep("../", select(2, string.gsub(inside, "/", "")))
end

local function exists(folder: any, name: string): boolean
	local ok, found = pcall(function() return lsp.fs.exists(folder:joinPath(name .. ".luau")) end)
	return ok and found
end

-- The parts of a list between its commas, leaving out those inside brackets.
local function split(list: string): { string }
	local parts = {}
	local depth, from = 0, 1
	for at = 1, #list do
		local c = string.sub(list, at, at)
		if string.find(c, "[%({%[<]") then depth += 1
		elseif string.find(c, "[%)}%]>]") and string.sub(list, at - 1, at) ~= "->" then depth -= 1
		elseif c == "," and depth == 0 then
			table.insert(parts, string.sub(list, from, at - 1))
			from = at + 1
		end
	end
	if string.find(list, "%S", from) then table.insert(parts, string.sub(list, from)) end
	return parts
end

local Plain: { [string]: boolean } = { any = true, boolean = true, buffer = true, ["nil"] = true, number = true, string = true, thread = true, unknown = true }

-- A type as written in a script, or any if that may have types of its own in it.
local function sharedType(written: string, code: string): string
	local kind = string.match((string.gsub(written, "%s+", " ")), "^ ?(.-) ?$")
	if kind == "" or string.find(kind, "[^%w_%s{}%(%)%?|&,%->:]") then return "any" end
	for word in string.gmatch(kind, Name) do
		if not Plain[word] and (not Types[word] or string.find(code, "%f[%w_]type%s+" .. word .. "%f[^%w_]")) then return "any" end
	end
	return kind
end

-- The name in a call of getscript, from its arguments.
local function askedFor(arguments: string): string?
	return string.match(arguments, "^%([^,]*,%s*\"([^\"\\\n]+)\"%s*%)$") or string.match(arguments, "^%([^,]*,%s*'([^'\\\n]+)'%s*%)$")
end

type Method = { dot: number, isMethod: boolean, name: string, from: number, takes: string }
type Script = {
	name: string, declared: number, isScript: boolean, isOpen: boolean, order: { string },
	fields: { [string]: string }, -- A name in quotes is the script getscript gives
	methods: { Method }, shared: { [string]: string },
}

-- What the script in a file has on its self, or nil if it doesn't return a table of its own.
local function scriptIn(source: string, code: string): Script?
	local script = string.match(code, "%f[%w_]return%s+(" .. Name .. ")%s*;?%s*$")
	local declared = script and string.match(code, "%f[%w_]()local%s+" .. script .. "%s*=")
	if not script or not declared then return nil end

	local fields: { [string]: string } = {}
	local order = {}
	local function add(name: string, kind: string)
		if Members[name] then return end
		if not fields[name] then table.insert(order, name) end
		if not fields[name] or fields[name] == "any" then fields[name] = kind end
	end

	local isScript = false
	local open = string.match(code, "^local%s+" .. script .. "%s*=%s*{()", declared)
	local isOpen = open == nil or string.find(code, "setmetatable%s*%(%s*" .. script .. "%f[^%w_]") ~= nil
	local properties = string.match(code, "%f[%w_]" .. script .. "%.Properties%s*=%s*(){")
	if properties then
		isScript = true
		for _, entry in entriesOf(source, code, properties) do add(entry.key, typeOf(entry.value, code)) end
	end

	local methods: { Method } = {}
	local shared: { [string]: string } = {}
	for dot, colon, name, from in string.gmatch(code, "%f[%w_]function%s+" .. script .. "()([%.:])(" .. Name .. ")%s*%(()") do
		local to = string.find(code, "[%)\n]", from) or #code + 1
		if string.sub(code, to, to) == "\n" then to = string.match(code, "^[^%(%)=]*()%)", to) or to end
		local takes = string.sub(code, from, to - 1)
		isScript = isScript or Callbacks[name] ~= nil
		table.insert(methods, { dot = dot, isMethod = colon == ":", name = name, from = from, takes = takes })

		local names = if colon == ":" then { "any" } else {}
		for argument in string.gmatch(takes, "([^,]+)") do
			local word = string.match(argument, "^%s*(" .. Name .. ")")
			table.insert(names, if word then `{word}: any` else "...any")
		end
		add(name, `({table.concat(names, ", ")}) -> ...any`)

		-- Others see the types it is written with too.
		local all = string.match(code, "^%b()", from - 1)
		if all and not Members[name] then
			local typed = if colon == ":" then { "self: any" } else {}
			for index, argument in split(string.sub(all, 2, -2)) do
				local word, kind = string.match(argument, "^%s*(" .. Name .. ")%s*:?(.*)$")
				local given = if index == 1 and Callbacks[name] and Callbacks[name] ~= "" then Callbacks[name] else "any"
				table.insert(typed, if word then `{word}: {if string.find(kind, "%S") then sharedType(kind, code) else given}` else "...any")
			end
			local gives = string.match(code, "^%s*:%s*([^\n]+)\n", from - 1 + #all)
			gives = gives and sharedType(gives, code)
			shared[name] = `({table.concat(typed, ", ")}) -> {if gives and gives ~= "any" then gives else "...any"}`
		end
	end

	for name, arguments in string.gmatch(source, "%f[%w_]self%.(" .. Name .. ")%s*=%s*getscript%s*(%b())") do
		local asked = askedFor(arguments)
		if asked and string.find(code, "%f[%w_]self%." .. name .. "%s*=%s*getscript%s*%(") then add(name, `"{asked}"`) end
	end
	for name in string.gmatch(code, "%f[%w_]self%.(" .. Name .. ")%s*[%+%-%*/%%%^%.]*=%f[^=]") do add(name, "any") end
	for name in string.gmatch(code, "%f[%w_]" .. script .. "%.(" .. Name .. ")%s*=%f[^=]") do
		if name ~= "Properties" then add(name, "any") end
	end
	return { name = script, declared = declared, isScript = isScript, isOpen = isOpen, order = order, fields = fields, methods = methods, shared = shared }
end

-- The scripts in the Assets folder, by the name getscript knows them by.
local SecondsBetweenLooks = 5
local files: { [string]: { any } } = {}
local lookedAt: number? = nil

local function look(folder: any)
	local ok, entries = pcall(lsp.fs.listDirectory, folder)
	if not ok then return end
	for _, entry in entries do
		local name = string.match(entry.fsPath, "[^/\\]+$") or ""
		local script = string.match(name, "^(.+)%.luau$")
		if script then
			files[script] = files[script] or {}
			table.insert(files[script], entry)
		elseif not string.find(name, ".", 1, true) then
			look(entry)
		end
	end
end

-- What the scripts with a name have, each with its code. Reads them as they are saved.
local function scriptsNamed(name: string): { { script: Script, code: string } }
	if not files[name] and (not lookedAt or os.clock() - lookedAt > SecondsBetweenLooks) then
		files = {}
		look(lsp.workspace.getRootUri():joinPath("Assets"))
		lookedAt = os.clock()
	end
	local found = {}
	for _, file in files[name] or {} do
		local ok, source = pcall(lsp.fs.readFile, file)
		if not ok then
			files[name] = nil -- Moved or deleted, so looked for again the next time
			continue
		end
		source = string.gsub(source, "\r\n", "\n")
		local code = codeOf(source)
		local script = scriptIn(source, code)
		if script then table.insert(found, { script = script, code = code }) end
	end
	return found
end

local function transform(source: string, context: PluginContext): { TextEdit }
	local code = codeOf(source)
	local starts = { 1 }
	for at in string.gmatch(source, "\n()") do table.insert(starts, at) end
	local edits = {}

	local function replace(from: number, to: number, text: string)
		local low, high = 1, #starts
		while low < high do
			local middle = (low + high + 1) // 2
			if starts[middle] <= from then low = middle else high = middle - 1 end
		end
		local column = from - starts[low] + 1
		table.insert(edits, { startLine = low, startColumn = column, endLine = low, endColumn = column + to - from, newText = text })
	end

	local up = toAssets(context.filePath)
	if up then
		for from, to in string.gmatch(code, "%f[%w_]require%s*%(?%s*[\"']() *()[\"']") do
			local name = string.sub(source, from, to - 1)
			local plain = string.gsub(name, "%.luau$", "")
			if string.find(name, "^[%.@]") then continue end
			local folder = lsp.Uri.file((string.gsub(context.filePath, "[^/\\]*$", "")))
			if exists(folder, plain) then
				if plain ~= name then replace(from, to, plain) end
			elseif exists(folder:joinPath(up .. "."), plain) then
				replace(from, to, up .. plain)
			end
		end
	end

	local script = scriptIn(source, code)
	if script and not script.isScript then script = nil end

	-- The types of the scripts this one gets, and of those they have got. They are read and not required, so they can all
	-- get each other.
	local given: { [string]: string } = {} -- By the script's name, and empty for one there isn't
	local taken: { [string]: boolean } = {}
	local declarations = {}
	local typeFor: (name: string) -> string

	local function written(kind: string): string
		local asked = string.match(kind, "^\"(.*)\"$")
		if asked then
			local found = typeFor(asked)
			return if found == "" then "any" else found .. "?"
		end
		for word in string.gmatch(kind, Name) do
			if Types[word] and string.find(code, "%f[%w_]type%s+" .. word .. "%f[^%w_]") then return "any" end
		end
		return kind
	end

	function typeFor(name: string): string
		if given[name] then return given[name] end
		given[name] = ""
		local found = scriptsNamed(name)
		if #found == 0 then return "" end
		local kind = string.gsub(name, "[^%w_]", "_") .. "Script"
		if string.find(kind, "^%d") then kind = "_" .. kind end
		while taken[kind] or Types[kind] or string.find(code, "%f[%w_]type%s+" .. kind .. "%f[^%w_]") do kind ..= "_" end
		taken[kind] = true
		given[name] = kind

		-- Which of several scripts with one name it is can't be told, so this has what any of them does.
		local all: { [string]: string } = {}
		local order = {}
		local isOpen = false
		for _, one in found do
			isOpen = isOpen or one.script.isOpen
			for _, member in one.script.order do
				local now = written(one.script.shared[member] or one.script.fields[member])
				if not all[member] then table.insert(order, member) end
				all[member] = if all[member] and all[member] ~= now then "any" else now
			end
		end
		local parts = {}
		for _, member in order do table.insert(parts, `{member}: {all[member]}`) end
		if isOpen then table.insert(parts, "[string]: any") end
		table.insert(declarations, `type {kind} = LuauSelf & \{ {table.concat(parts, ", ")} \}; `)
		return kind
	end

	if not string.find(code, "function%s+getscript%f[^%w_]") and not string.find(code, "local%s+getscript%f[^%w_]") then
		for from, open in string.gmatch(code, "%f[%w_]()getscript%s*()%(") do
			local arguments = string.match(code, "^%b()", open)
			local asked = arguments and askedFor(string.sub(source, open, open + #arguments - 1))
			-- On a line of its own, what it is put in brackets for would be read as a call of what the line before ends with.
			local before = string.match(string.sub(code, 1, from - 1), "([^%s])%s*$") or ""
			local word = string.match(string.sub(code, 1, from - 1), "(" .. Name .. ")%s*$") or ""
			local isValue = string.find(before, "[=%(,{%[<>%+%-%*/%^%%#]") or word == "return" or word == "and" or word == "or" or word == "not" or word == "if" or word == "elseif" or word == "while" or word == "until" or word == "in"
			if not arguments or not asked or not isValue then continue end
			local kind = typeFor(asked)
			if kind == "" then continue end
			replace(from, from, "(")
			replace(open + #arguments, open + #arguments, ` :: {kind}?)`)
		end
	end

	local header = ""
	if script then
		local parts = {}
		for _, name in script.order do table.insert(parts, `{name}: {written(script.fields[name])}`) end
		if script.isOpen then table.insert(parts, "[string]: any") end
		header = `type {script.name}Self = LuauSelf & \{ {table.concat(parts, ", ")} \}; `
	end
	header = table.concat(declarations) .. header
	local top = if script then script.declared else string.match(code, "^%s*()")
	if header ~= "" then replace(top, top, header) end
	if not script then return edits end

	for _, method in script.methods do
		if not method.isMethod then continue end
		replace(method.dot, method.dot + 1, ".")
		replace(method.from, method.from, if string.find(method.takes, "%S") then `self: {script.name}Self, ` else `self: {script.name}Self`)
		local given = Callbacks[method.name]
		local after = string.match(method.takes, "^%s*" .. Name .. "()%s*$") or string.match(method.takes, "^%s*" .. Name .. "()%s*,")
		if given and given ~= "" and after then replace(method.from + after - 1, method.from + after - 1, ": " .. given) end
	end
	return edits
end

return { transformSource = transform } :: PluginApi
