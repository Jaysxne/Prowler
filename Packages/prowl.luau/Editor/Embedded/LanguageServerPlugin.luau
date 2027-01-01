-- Written by Prowler, which replaces it. Tells the Luau Language Server what Prowl does with a script: what `self` is, what
-- the functions it calls are given, and that `require` also looks from the Assets folder.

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

	local script = string.match(code, "%f[%w_]return%s+(" .. Name .. ")%s*;?%s*$")
	local declared = script and string.match(code, "%f[%w_]()local%s+" .. script .. "%s*=")
	if not script or not declared then return edits end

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

	local methods = {}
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
	end
	if not isScript then return edits end

	for name in string.gmatch(code, "%f[%w_]self%.(" .. Name .. ")%s*[%+%-%*/%%%^%.]*=%f[^=]") do add(name, "any") end
	for name in string.gmatch(code, "%f[%w_]" .. script .. "%.(" .. Name .. ")%s*=%f[^=]") do
		if name ~= "Properties" then add(name, "any") end
	end

	local parts = {}
	for _, name in order do table.insert(parts, `{name}: {fields[name]}`) end
	if isOpen then table.insert(parts, "[string]: any") end
	replace(declared, declared, `type {script}Self = LuauSelf & \{ {table.concat(parts, ", ")} \}; `)

	for _, method in methods do
		if not method.isMethod then continue end
		replace(method.dot, method.dot + 1, ".")
		replace(method.from, method.from, if string.find(method.takes, "%S") then `self: {script}Self, ` else `self: {script}Self`)
		local given = Callbacks[method.name]
		local after = string.match(method.takes, "^%s*" .. Name .. "()%s*$") or string.match(method.takes, "^%s*" .. Name .. "()%s*,")
		if given and given ~= "" and after then replace(method.from + after - 1, method.from + after - 1, ": " .. given) end
	end
	return edits
end

return { transformSource = transform } :: PluginApi
