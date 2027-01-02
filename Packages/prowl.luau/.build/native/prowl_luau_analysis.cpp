// Luau's type checker with its new solver, behind a small C interface. Only the editor loads this.
//
// Luau knows nothing about what self is in `function Script:Update()`, so a script for an object is checked with small
// additions to its source: a type for self, made of the component, the script's properties and what it sets on self, and
// the types of the engine's callbacks. Positions in errors are put back to where they are in the file.

#include "Luau/AstQuery.h"
#include "Luau/Autocomplete.h"
#include "Luau/BuiltinDefinitions.h"
#include "Luau/Common.h"
#include "Luau/ConfigResolver.h"
#include "Luau/ConstraintGenerator.h"
#include "Luau/ConstraintSolver.h"
#include "Luau/DataFlowGraph.h"
#include "Luau/Error.h"
#include "Luau/ExperimentalFlags.h"
#include "Luau/FileResolver.h"
#include "Luau/Frontend.h"
#include "Luau/Normalize.h"
#include "Luau/Parser.h"
#include "Luau/TypeFunction.h"
#include "Luau/TypePack.h"
#include "Luau/VisitType.h"

#include <algorithm>
#include <cstring>
#include <functional>
#include <map>
#include <set>
#include <sstream>
#include <string>
#include <unordered_map>
#include <vector>

#if defined(_WIN32)
#define PA_API extern "C" __declspec(dllexport)
#else
#define PA_API extern "C" __attribute__((visibility("default")))
#endif

using namespace Luau;

// Text handed over by the host stays valid until its next call.
struct PaHost
{
    // The source of a module, or null. extra is lines of "name:type" for what the script lists in its Properties.
    const char* (*read)(const char* module, const char** extra);
    // The module a path in a require means, or null.
    const char* (*resolve)(const char* from, const char* path);
    // severity is 1 where a module can't be read at all, and 0 for what it does wrong.
    void (*report)(const char* module, int line, int column, int end_line, int end_column, int severity, const char* message);
    // Something that can be written at a position, or is there, as a PaKind. text has a line for each way to use it. gives is
    // its type in short, or what calling it returns. is_method is 1 for what is called on an object, with a colon.
    void (*suggest)(const char* name, int kind, int is_method, const char* gives, const char* text);
};

enum PaKind
{
    PA_VALUE,
    PA_FUNCTION,
    PA_EVENT,
    PA_CLASS,
    PA_TYPE,
    PA_LOCAL,
    PA_KEYWORD,
    PA_TEXT,
};

namespace
{

struct Insertion
{
    Position at;
    std::string text;
};

// Names set on self, and the type each has when every value it is given is plainly of the same one.
using Fields = std::map<std::string, std::string>;

const char* const kAny = "any";

struct Prepared
{
    std::string source;
    std::vector<Insertion> insertions; // In order
    std::string script;                         // The name of the table it returns, if it is for an object
    std::string self;                           // What the type of its self is called
    std::set<std::string> asked;                // The names of the scripts it gets, whose types it was given
    std::map<std::string, std::string> methods; // The functions of that, with what each takes

    Position original(Position p) const
    {
        // Every insertion is without line breaks, so only columns after one on its line are off.
        unsigned shift = 0;
        for (const Insertion& insertion : insertions)
        {
            if (insertion.at.line != p.line) continue;
            unsigned start = insertion.at.column + shift;
            if (p.column <= start) break;
            unsigned length = unsigned(insertion.text.size());
            if (p.column < start + length) return insertion.at;
            shift += length;
        }
        return {p.line, p.column - shift};
    }

    // Where a position in the file is now. One right at an insertion stays before it, unless what follows it is meant.
    Position changed(Position p, bool is_start = false) const
    {
        unsigned shift = 0;
        for (const Insertion& insertion : insertions)
            if (insertion.at.line == p.line && (insertion.at.column < p.column || (is_start && insertion.at == p))) shift += unsigned(insertion.text.size());
        return {p.line, p.column + shift};
    }
};

std::string literal_type(AstExpr* value)
{
    if (AstExprUnary* unary = value->as<AstExprUnary>(); unary && unary->op == AstExprUnary::Minus) value = unary->expr;
    if (value->is<AstExprConstantNumber>()) return "number";
    if (value->is<AstExprConstantString>() || value->is<AstExprInterpString>()) return "string";
    if (value->is<AstExprConstantBool>()) return "boolean";
    return kAny;
}

void add_field(Fields& fields, const std::string& name, const std::string& type)
{
    auto [found, added] = fields.emplace(name, type);
    if (!added && found->second != type) found->second = kAny;
}

AstLocal* local_of(AstExpr* expr)
{
    AstExprLocal* local = expr->as<AstExprLocal>();
    return local ? local->local : nullptr;
}

// Whether a type has a part the checker had to guess, or couldn't work out.
struct FindUnsure : TypeOnceVisitor
{
    bool found = false;

    FindUnsure() : TypeOnceVisitor("FindUnsure", /* skipBoundTypes */ true) {}

    bool unsure() { found = true; return false; }
    bool visit(TypeId) override { return !found; }
    bool visit(TypeId, const FreeType&) override { return unsure(); }
    bool visit(TypeId, const GenericType&) override { return unsure(); }
    bool visit(TypeId, const ErrorType&) override { return unsure(); }
    bool visit(TypeId, const UnknownType&) override { return unsure(); }
    bool visit(TypeId, const NeverType&) override { return unsure(); }
    bool visit(TypeId, const BlockedType&) override { return unsure(); }
    bool visit(TypeId, const PendingExpansionType&) override { return unsure(); }
    bool visit(TypeId, const NegationType&) override { return unsure(); }
    bool visit(TypeId, const ExternType&) override { return false; } // The engine's are all written out
    bool visit(TypePackId, const FreeTypePack&) override { return unsure(); }
    bool visit(TypePackId, const GenericTypePack&) override { return unsure(); }
};

bool is_unsure(TypeId type)
{
    FindUnsure visitor;
    visitor.traverse(type);
    return visitor.found;
}

// A local that starts as nil, or a table that starts empty, is guessed to stay that way, so neither counts as certain.
bool is_certain(TypeId type)
{
    type = follow(type);
    if (isNil(type) || isOptional(type)) return false;
    if (const TableType* table = get<TableType>(type); table && table->props.empty() && !table->indexer) return false;
    return !is_unsure(type);
}

// What a script's own tables hold is a guess, so whether one fits another kind of table is too.
bool has_table(TypeId type)
{
    type = follow(type);
    if (const UnionType* options = get<UnionType>(type)) return std::any_of(begin(options), end(options), has_table);
    return get<TableType>(type) || get<MetatableType>(type);
}

struct FindCall : AstVisitor
{
    Location at;
    AstExprCall* found = nullptr; // The innermost

    explicit FindCall(Location at) : at(at) {}

    bool visit(AstExprCall* node) override
    {
        if (!node->location.encloses(at)) return true;
        found = node;
        return true;
    }
};

// What a script's functions put on self. Something set on any other variable may be self by another name, or a parameter it
// is passed as, so those names count as well, without a type.
struct SelfFields : AstVisitor
{
    std::set<AstLocal*> selves;
    Fields& fields;
    Fields others;
    bool open = false; // Whether it can have fields that aren't written out
    std::function<std::string(AstExpr*)> type_of;

    SelfFields(Fields& fields, std::function<std::string(AstExpr*)> type_of) : fields(fields), type_of(std::move(type_of)) {}

    bool is_self(AstExpr* expr) const { return selves.count(local_of(expr)) != 0; }

    bool visit(AstStatAssign* node) override
    {
        for (size_t i = 0; i < node->vars.size; i++)
        {
            if (AstExprIndexName* index = node->vars.data[i]->as<AstExprIndexName>())
            {
                if (is_self(index->expr)) add_field(fields, index->index.value, i < node->values.size ? type_of(node->values.data[i]) : kAny);
                else add_field(others, index->index.value, kAny);
            }
            else if (AstExprIndexExpr* index = node->vars.data[i]->as<AstExprIndexExpr>())
                open |= is_self(index->expr);
        }
        return true;
    }

    bool visit(AstExprCall* node) override
    {
        // A function of another script, or rawset, can add anything to a self it is given.
        AstExprIndexName* index = node->func->as<AstExprIndexName>();
        AstExprGlobal* global = node->func->as<AstExprGlobal>();
        if ((index && index->op == '.' && local_of(index->expr)) || (global && global->name == "rawset"))
            for (AstExpr* argument : node->args) open |= is_self(argument);
        return true;
    }
};

// Globals a script makes itself, by setting them.
struct OwnGlobals : AstVisitor
{
    std::set<std::string>& names;

    explicit OwnGlobals(std::set<std::string>& names) : names(names) {}

    void add(AstExpr* expr)
    {
        if (AstExprGlobal* global = expr->as<AstExprGlobal>()) names.insert(global->name.value);
    }

    bool visit(AstStatAssign* node) override
    {
        for (AstExpr* var : node->vars) add(var);
        return true;
    }

    bool visit(AstStatFunction* node) override
    {
        add(node->name);
        return true;
    }
};

// A script's functions wherever they are, as an unfinished line makes those after it part of the one it is in.
struct FindMethods : AstVisitor
{
    AstLocal* script;
    std::vector<AstStatFunction*>& found;

    FindMethods(AstLocal* script, std::vector<AstStatFunction*>& found) : script(script), found(found) {}

    bool visit(AstStatFunction* node) override
    {
        AstExprIndexName* index = node->name->as<AstExprIndexName>();
        if (index && local_of(index->expr) == script && std::find(found.begin(), found.end(), node) == found.end()) found.push_back(node);
        return true;
    }
};

// The declaration of a type that a place is in. Also the parameter a function around the place has one of the same name as,
// if that is all that keeps what is there from being the type with its own parameters.
struct FindAlias : AstVisitor
{
    Location at;
    AstStatTypeAlias* found = nullptr;
    std::string hidden;

    explicit FindAlias(Location at) : at(at) {}

    bool visit(AstStatTypeAlias* node) override
    {
        if (node->location.encloses(at)) found = node;
        return found == node;
    }

    bool visit(AstType*) override { return true; }

    bool visit(AstTypeReference* node) override
    {
        if (!found || !(node->location == at)) return true;
        bool own = node->parameters.size == found->generics.size;
        for (size_t i = 0; own && i < node->parameters.size; i++)
        {
            AstTypeReference* given = node->parameters.data[i].type ? node->parameters.data[i].type->as<AstTypeReference>() : nullptr;
            own = given && !given->prefix && given->name == found->generics.data[i]->name;
        }
        if (!own) hidden.clear();
        return true;
    }

    bool visit(AstTypeFunction* node) override
    {
        if (!found || !node->location.encloses(at)) return true;
        for (AstGenericType* own : node->generics)
            for (AstGenericType* outer : found->generics)
                if (own->name == outer->name) hidden = own->name.value;
        return true;
    }
};

// The name in the last line that returns one, for a script whose end can't be read.
std::string returned_name(const std::string& source)
{
    const std::string start = "return ";
    for (size_t end = source.size(); end != std::string::npos && end > 0;)
    {
        size_t line = source.rfind('\n', end - 1);
        size_t from = line == std::string::npos ? 0 : line + 1;
        if (source.compare(from, start.size(), start) == 0)
        {
            size_t name = from + start.size(), last = name;
            while (last < source.size() && (isalnum((unsigned char)source[last]) || source[last] == '_')) last++;
            return source.substr(name, last - name);
        }
        end = line;
    }
    return "";
}

// A script's text, and what that says of its self.
struct Analysis
{
    Allocator allocator;
    AstNameTable names{allocator};
    ParseResult parsed;
    AstLocal* script = nullptr; // The table it returns
    bool is_script = false;     // Whether that has something only a script for an object does
    bool open = false;          // Whether self can have more than is written out
    Fields fields;              // What self has, other than functions
    std::vector<AstStatFunction*> methods;
    std::set<std::string> own_types;
};

// What one script has, for others that get it.
struct Described
{
    bool open = false;
    Fields fields;
    Fields methods; // The type of each
};

// Stands in a type for the self of the script with the name between two of them, until it is written for a script that has one.
const char kScriptMark = '\x01';

// Calls of getscript that say which script.
struct FindGotten : AstVisitor
{
    std::vector<std::pair<Position, std::string>> found; // Where the name of the function ends

    static std::string name_of(AstExpr* expr)
    {
        AstExprCall* call = expr->as<AstExprCall>();
        AstExprGlobal* function = call ? call->func->as<AstExprGlobal>() : nullptr;
        AstExprConstantString* name = function && function->name == "getscript" && call->args.size == 2 ? call->args.data[1]->as<AstExprConstantString>() : nullptr;
        return name && !memchr(name->value.data, kScriptMark, name->value.size) ? std::string(name->value.data, name->value.size) : "";
    }

    bool visit(AstExprCall* node) override
    {
        if (std::string name = name_of(node); !name.empty()) found.push_back({node->func->location.end, name});
        return true;
    }
};

// Whether a type is written with nothing but names that mean the same in every script.
struct FindOwnTypes : AstVisitor
{
    std::function<bool(const std::string&)> is_shared;
    bool found = false;

    bool visit(AstType*) override { return true; }
    bool visit(AstTypePack*) override { return true; }
    bool visit(AstTypeTypeof*) override { found = true; return false; }
    bool visit(AstTypeError*) override { found = true; return false; }
    bool visit(AstTypePackGeneric*) override { found = true; return false; }
    bool visit(AstTypeFunction* node) override
    {
        found |= node->generics.size > 0 || node->genericPacks.size > 0;
        return true;
    }
    bool visit(AstTypeReference* node) override
    {
        found |= node->prefix || !is_shared(node->name.value);
        return true;
    }
};

// What a function returns, leaving out those inside it.
struct FindReturns : AstVisitor
{
    std::vector<AstStatReturn*> found;

    bool visit(AstExprFunction*) override { return false; }
    bool visit(AstStatReturn* node) override
    {
        found.push_back(node);
        return true;
    }
};

// The name getscript knows a script by, from its path.
std::string stem(const std::string& path)
{
    size_t slash = path.find_last_of('/'), from = slash == std::string::npos ? 0 : slash + 1, dot = path.find_last_of('.');
    return path.substr(from, dot == std::string::npos || dot < from ? std::string::npos : dot - from);
}

struct Checker : FileResolver, ConfigResolver
{
    PaHost host;
    Config config;
    std::string self_base;
    std::unordered_map<std::string, std::string> callbacks; // By name, the type of the callback's parameter
    std::unordered_map<std::string, Prepared> prepared;
    std::unordered_map<std::string, std::set<std::string>> own_globals; // By module
    std::set<std::string> explicit_modes; // Modules that say how strictly to check them
    ModulePtr definition_module; // Holds the engine's types
    std::set<const ExternType*> classes; // The types of the engine's types as values, which have what is static
    std::unordered_map<const ExternType*, std::string> type_names; // What the definitions call each of the engine's types
    const std::string class_suffix = "__class"; // Ends the names of those
    std::set<std::string> hidden_types;  // Names only the definitions use
    std::map<std::string, std::set<std::string>> named; // The modules there are, by what getscript calls them
    std::unordered_map<std::string, std::optional<Described>> described; // By module. None for one that isn't a script
    std::unique_ptr<Frontend> frontend;
    std::string error;

    explicit Checker(const PaHost& host) : host(host)
    {
        config.mode = Mode::Strict;
        config.parseOptions.allowDeclarationSyntax = true;
        FrontendOptions options;
        options.moduleTimeLimitSec = 10.0;
        options.retainFullTypeGraphs = true;
        frontend = std::make_unique<Frontend>(SolverMode::New, this, this, options);
    }

    const Config& getConfig(const ModuleName&, const TypeCheckLimits&) const override { return config; }

    std::optional<SourceCode> readSource(const ModuleName& name) override
    {
        const char* extra = nullptr;
        const char* source = host.read(name.c_str(), &extra);
        if (!source) return std::nullopt;
        std::string text = source, properties = extra ? extra : "";
        Prepared& result = prepared[name];
        result = {};
        explicit_modes.erase(name);
        prepare(name, text, properties, result);
        return SourceCode{result.source, SourceCode::Module};
    }

    std::optional<ModuleInfo> resolveModule(const ModuleInfo* context, AstExpr* expr, const TypeCheckLimits&) override
    {
        AstExprConstantString* path = expr->as<AstExprConstantString>();
        if (!path || !context) return std::nullopt;
        std::string text(path->value.data, path->value.size);
        const char* found = host.resolve(context->name.c_str(), text.c_str());
        // An unknown one gets a name no module has, so that it is reported.
        return ModuleInfo{found ? std::string(found) : text};
    }

    // The type of a value written with nothing but the engine's names, such as Color.Red or Float3.new(1, 2, 3).
    std::optional<TypeId> engine_type(AstExpr* value, const std::set<std::string>& own)
    {
        if (AstExprGroup* group = value->as<AstExprGroup>()) return engine_type(group->expr, own);
        if (AstExprGlobal* global = value->as<AstExprGlobal>())
        {
            if (own.count(global->name.value)) return std::nullopt;
            return frontend->globals.globalScope->lookup(global->name);
        }
        if (AstExprIndexName* index = value->as<AstExprIndexName>())
        {
            std::optional<TypeId> of = engine_type(index->expr, own);
            const ExternType* type = of ? extern_of(*of) : nullptr;
            const Property* found = type ? lookupExternTypeProp(type, index->index.value) : nullptr;
            return found ? found->readTy : std::nullopt;
        }
        AstExprCall* call = value->as<AstExprCall>();
        std::optional<TypeId> called = call ? engine_type(call->func, own) : std::nullopt;
        if (!called) return std::nullopt;
        if (const ExternType* type = extern_of(*called); type && classes.count(type)) return instance_of(type);
        std::optional<TypeId> gives;
        for (const FunctionType* function : functions(follow(*called)))
        {
            std::vector<TypeId> head = flatten(function->retTypes).first;
            if (is_catch_all(function)) continue;
            if (head.empty() || (gives && follow(*gives) != follow(head[0]))) return std::nullopt;
            gives = head[0];
        }
        return gives;
    }

    // What one of the engine's types is, given what it is as a value.
    std::optional<TypeId> instance_of(const ExternType* as_value)
    {
        auto name = type_names.find(as_value);
        if (name == type_names.end()) return std::nullopt;
        std::optional<TypeFun> found = frontend->globals.globalScope->lookupType(name->second.substr(0, name->second.size() - class_suffix.size()));
        return found ? std::optional<TypeId>(found->type) : std::nullopt;
    }

    // The name of the type of a value, as far as the value alone says it. One of the engine's types that is listed in
    // Properties stands for an object of it, and alone in a table for a list of them.
    std::string value_type(AstExpr* value, const std::set<std::string>& own, bool is_property)
    {
        if (AstExprTable* table = is_property ? value->as<AstExprTable>() : nullptr)
        {
            if (table->items.size != 1 || table->items.data[0].kind != AstExprTable::Item::List) return kAny;
            AstExpr* item = table->items.data[0].value;
            std::optional<TypeId> type = engine_type(item, own);
            const ExternType* as_value = type ? extern_of(*type) : nullptr;
            std::string name = as_value && classes.count(as_value) ? value_type(item, own, true) : kAny;
            return name == kAny ? kAny : "{" + name + "}";
        }
        if (std::string script = is_property || own.count("getscript") ? "" : FindGotten::name_of(value); !script.empty()) return kScriptMark + script + kScriptMark;
        std::string literal = literal_type(value);
        std::optional<TypeId> type = literal == kAny ? engine_type(value, own) : std::nullopt;
        if (!type) return literal;
        const ExternType* found = extern_of(*type);
        if (found && classes.count(found))
        {
            std::optional<TypeId> instance = is_property ? instance_of(found) : std::nullopt;
            const ExternType* object = instance ? get<ExternType>(follow(*instance)) : nullptr;
            std::optional<TypeFun> objects = frontend->globals.globalScope->lookupType("EngineObject");
            const ExternType* base = objects ? get<ExternType>(follow(objects->type)) : nullptr;
            if (!object || !base || !isSubclass(object, base)) return kAny;
            found = object;
        }
        else if (found != get<ExternType>(follow(*type))) return kAny;
        if (found)
        {
            auto name = type_names.find(found);
            return name == type_names.end() ? kAny : name->second;
        }
        const PrimitiveType* primitive = get<PrimitiveType>(follow(*type));
        if (!primitive) return kAny;
        return primitive->type == PrimitiveType::Number ? "number" : primitive->type == PrimitiveType::String ? "string" : primitive->type == PrimitiveType::Boolean ? "boolean" : kAny;
    }

    // Works out what a script's self has from its text, which says enough without checking it.
    void analyze(const std::string& name, const std::string& source, const std::string& properties, Analysis& out)
    {
        out.parsed = Parser::parse(source.data(), source.size(), out.names, out.allocator, {});
        ParseResult& parsed = out.parsed;
        if (!parsed.root || parsed.root->body.size == 0) return;

        OwnGlobals globals(own_globals[name] = {});
        parsed.root->visit(&globals);

        // A script for an object returns a local table that has Properties or one of the engine's callbacks.
        AstStatBlock* root = parsed.root;
        AstStatReturn* last = root->body.data[root->body.size - 1]->as<AstStatReturn>();
        AstLocal* script = last && last->list.size == 1 ? local_of(last->list.data[0]) : nullptr;
        if (!script && !parsed.errors.empty())
        {
            // Being written. What can be read is still worth knowing.
            std::string name = returned_name(source);
            for (AstStat* stat : root->body)
                if (AstStatLocal* local = stat->as<AstStatLocal>())
                    for (AstLocal* var : local->vars)
                        if (name == var->name.value) script = var;
        }
        for (AstStat* stat : root->body)
        {
            if (AstStatTypeAlias* alias = stat->as<AstStatTypeAlias>())
                out.own_types.insert(alias->name.value);
            else if (AstStatTypeFunction* function = stat->as<AstStatTypeFunction>())
                out.own_types.insert(function->name.value); // So is `type` above `function Script:Start()`, while one is being written
        }
        if (!script) return;

        out.script = script;
        bool& is_script = out.is_script;
        bool& open = out.open;
        is_script = !properties.empty();
        Fields& fields = out.fields;
        std::vector<AstStatFunction*>& methods = out.methods;
        const std::set<std::string>& own_types = out.own_types;
        const std::set<std::string>& own = own_globals[name];
        Fields listed; // In Properties
        bool lists_all = parsed.errors.empty();
        auto add_member = [&](const std::string& member, AstExpr* value)
        {
            add_field(fields, member, value_type(value, own, false));
            if (member != "Properties") return;
            AstExprTable* table = value->as<AstExprTable>();
            if (!table) { open = true; lists_all = false; return; }
            // A mistake further down, such as a line being written, says nothing of what is listed here.
            lists_all = std::none_of(parsed.errors.begin(), parsed.errors.end(), [&](const ParseError& found) { return found.getLocation().begin < table->location.end; });
            for (const AstExprTable::Item& item : table->items)
            {
                AstExprConstantString* key = item.key ? item.key->as<AstExprConstantString>() : nullptr;
                if (key) listed[std::string(key->value.data, key->value.size)] = value_type(item.value, own, true);
                else { open = true; lists_all = false; }
            }
        };
        auto see = [&](const std::string& member)
        {
            open |= member == "__index"; // Others are based on it, and self can be one of them
            is_script |= member == "Properties" || callbacks.count(member) != 0;
        };

        for (AstStat* stat : root->body)
        {
            if (AstStatLocal* local = stat->as<AstStatLocal>())
            {
                for (size_t i = 0; i < local->vars.size; i++)
                {
                    if (local->vars.data[i] != script) continue;
                    AstExprTable* table = i < local->values.size ? local->values.data[i]->as<AstExprTable>() : nullptr;
                    if (!table || local->vars.data[i]->annotation) { open = true; continue; } // Made from something else, such as a base
                    for (const AstExprTable::Item& item : table->items)
                    {
                        AstExprConstantString* key = item.key ? item.key->as<AstExprConstantString>() : nullptr;
                        if (item.kind != AstExprTable::Item::Record || !key) { open = true; continue; }
                        std::string member(key->value.data, key->value.size);
                        see(member);
                        add_member(member, item.value);
                    }
                }
            }
            else if (AstStatFunction* function = stat->as<AstStatFunction>())
            {
                AstExprIndexName* index = function->name->as<AstExprIndexName>();
                if (!index || local_of(index->expr) != script) continue;
                see(index->index.value);
                methods.push_back(function);
            }
            else if (AstStatAssign* assign = stat->as<AstStatAssign>())
            {
                for (size_t i = 0; i < assign->vars.size; i++)
                {
                    if (local_of(assign->vars.data[i]) == script) open = true;
                    AstExprIndexName* index = assign->vars.data[i]->as<AstExprIndexName>();
                    if (!index || local_of(index->expr) != script) continue;
                    see(index->index.value);
                    if (i < assign->values.size) add_member(index->index.value, assign->values.data[i]);
                    else add_field(fields, index->index.value, kAny);
                }
            }
            else if (AstStatExpr* statement = stat->as<AstStatExpr>())
            {
                // setmetatable(Script, ...) gives it members from elsewhere.
                AstExprCall* call = statement->expr->as<AstExprCall>();
                AstExprGlobal* called = call ? call->func->as<AstExprGlobal>() : nullptr;
                if (called && called->name == "setmetatable" && call->args.size > 0 && local_of(call->args.data[0]) == script) open = true;
            }
        }
        if (!parsed.errors.empty())
        {
            size_t known = methods.size();
            FindMethods finder(script, methods);
            root->visit(&finder);
            for (size_t i = known; i < methods.size(); i++) see(methods[i]->name->as<AstExprIndexName>()->index.value);
        }
        SelfFields visitor(fields, [&](AstExpr* value) { return value_type(value, own, false); });
        for (AstStatFunction* method : methods)
            if (method->func->self)
                visitor.selves.insert(method->func->self);
        root->visit(&visitor);
        open |= visitor.open;
        for (const auto& [field, type] : visitor.others) fields.emplace(field, type);

        std::istringstream lines(properties);
        for (std::string line; std::getline(lines, line);)
        {
            // The host knows these from running the script as it was last saved, so they only add to what is written now.
            size_t colon = line.find(':');
            if (colon == std::string::npos) continue;
            auto written = listed.find(line.substr(0, colon));
            if (written == listed.end() && !lists_all) listed[line.substr(0, colon)] = line.substr(colon + 1);
            else if (written != listed.end() && written->second == kAny) written->second = line.substr(colon + 1);
        }
        for (const auto& [field, type] : listed) fields[field] = type;
        for (auto& [field, type] : fields)
            if (own_types.count(type[0] == '{' ? type.substr(1, type.size() - 2) : type)) type = kAny; // The script means another type by that name
        for (AstStatFunction* method : methods) fields.erase(method->name->as<AstExprIndexName>()->index.value);
    }

    // A type as written in a script, if it means the same in others.
    std::string shared_type(AstType* type, const std::string& source, const std::set<std::string>& own_types)
    {
        FindOwnTypes visitor;
        visitor.is_shared = [&](const std::string& name) { return !own_types.count(name) && frontend->globals.globalScope->lookupType(name).has_value(); };
        type->visit(&visitor);
        if (visitor.found) return kAny;
        std::string text = slice(source, type->location);
        if (text.empty() || text.find("--") != std::string::npos) return kAny;
        for (char& c : text)
            if (c == '\n' || c == '\r') c = ' ';
        return text;
    }

    static std::string slice(const std::string& source, Location at)
    {
        size_t start = 0, line = 0, from = std::string::npos;
        for (;; line++)
        {
            if (line == at.begin.line) from = start + at.begin.column;
            if (line == at.end.line) break;
            start = source.find('\n', start);
            if (start == std::string::npos) return "";
            start++;
        }
        size_t to = start + at.end.column;
        return from < to && to <= source.size() ? source.substr(from, to - from) : "";
    }

    // What a function gives, as far as its text says it.
    std::string returned_type(AstExprFunction* function, const std::string& source, const Analysis& script, const std::set<std::string>& own)
    {
        if (function->returnAnnotation)
        {
            AstTypePackExplicit* given = function->returnAnnotation->as<AstTypePackExplicit>();
            if (!given || given->typeList.tailType) return "...any";
            std::string types;
            for (AstType* type : given->typeList.types) types += (types.empty() ? "" : ", ") + shared_type(type, source, script.own_types);
            return "(" + types + ")";
        }

        FindReturns visitor;
        function->body->visit(&visitor);
        bool has_value = false;
        for (AstStatReturn* found : visitor.found)
        {
            has_value |= found->list.size > 0;
            if (found->list.size > 1 || (found->list.size == 1 && found->list.data[0]->is<AstExprVarargs>())) return "...any";
        }
        if (!has_value) return "()";

        // Nil where it ends without returning anything.
        bool can_be_nil = function->body->body.size == 0 || !function->body->body.data[function->body->body.size - 1]->is<AstStatReturn>();
        std::string type;
        for (AstStatReturn* found : visitor.found)
        {
            AstExpr* value = found->list.size > 0 ? found->list.data[0] : nullptr;
            if (!value || value->is<AstExprConstantNil>()) { can_be_nil = true; continue; }
            std::string now = value_type(value, own, false);
            AstExprIndexName* index = value->as<AstExprIndexName>();
            if (index && function->self && local_of(index->expr) == function->self)
                if (auto field = script.fields.find(index->index.value); field != script.fields.end()) now = field->second;
            if (now == kAny || (!type.empty() && type != now) || script.own_types.count(now)) return now == kAny && value->is<AstExprCall>() ? "...any" : kAny;
            type = now;
        }
        return type.empty() ? kAny : can_be_nil ? type + "?" : type;
    }

    // What a module's script has, or null if it returns something else.
    const Described* describe_script(const std::string& module)
    {
        auto known = described.find(module);
        if (known != described.end()) return known->second ? &*known->second : nullptr;
        std::optional<Described>& out = described[module];

        const char* extra = nullptr;
        const char* read = host.read(module.c_str(), &extra);
        if (!read) return nullptr;
        std::string source = read, properties = extra ? extra : "";
        Analysis script;
        analyze(module, source, properties, script);
        if (!script.script) return nullptr;

        out.emplace();
        out->open = script.open;
        out->fields = script.fields;
        const std::set<std::string>& own = own_globals[module];
        for (AstStatFunction* method : script.methods)
        {
            AstExprIndexName* index = method->name->as<AstExprIndexName>();
            AstExprFunction* function = method->func;
            auto callback = callbacks.find(index->index.value);
            std::string takes = function->self ? "self: any" : "";
            for (AstLocal* argument : function->args)
            {
                std::string type = argument->annotation ? shared_type(argument->annotation, source, script.own_types)
                    : argument == function->args.data[0] && callback != callbacks.end() && !callback->second.empty() ? callback->second : kAny;
                takes += (takes.empty() ? "" : ", ") + std::string(argument->name.value) + ": " + type;
            }
            if (function->vararg) takes += takes.empty() ? "...any" : ", ...any";
            out->methods[index->index.value] = "(" + takes + ") -> " + returned_type(function, source, script, own);
        }
        return &*out;
    }

    // The declaration of a type for a script's self. What is set on it goes to the component where that has a member of the
    // name, which keeps its own type, while the script's functions are found before the component's.
    std::string declare_self(const std::string& name, const Described& has)
    {
        std::string declared = "declare extern type " + name + " extends " + self_base + " with ";
        const ExternType* base = nullptr;
        if (std::optional<TypeFun> found = frontend->globals.globalScope->lookupType(self_base)) base = get<ExternType>(follow(found->type));
        for (const Fields* members : {&has.fields, &has.methods})
            for (const auto& [member, type] : *members)
                if ((members == &has.methods || !base || !lookupExternTypeProp(base, member)) && member.find_first_of("\"\\\n\r") == std::string::npos) declared += "[\"" + member + "\"]: " + type + " ";
        if (has.open) declared += "[string]: any ";
        return declared + "end ";
    }

    static bool is_word(char c) { return isalnum((unsigned char)c) || c == '_'; }

    // The types of the scripts one gets with getscript, and of those they have got, each declared in it under a name of its
    // own. None of them depends on another being checked, so they can all get each other.
    struct Gotten
    {
        Checker& checker;
        const std::string& module;
        const Analysis& script;
        Prepared& out;
        std::map<std::string, std::string> types; // By the script's name, and empty for one there isn't
        std::vector<std::string> waiting;
        std::set<std::string> taken;

        const std::string& type_of(const std::string& name)
        {
            auto [found, added] = types.emplace(name, "");
            if (!added) return found->second;
            out.asked.insert(name);
            auto modules = checker.named.find(name);
            if (modules == checker.named.end()) return found->second;
            if (!out.self.empty() && modules->second.size() == 1 && *modules->second.begin() == module) return found->second = out.self;
            if (std::none_of(modules->second.begin(), modules->second.end(), [&](const std::string& path) { return checker.describe_script(path) != nullptr; })) return found->second;

            std::string type;
            for (char c : name) type += is_word(c) ? c : '_';
            if (isdigit((unsigned char)type[0])) type = "_" + type;
            while (type == out.self || script.own_types.count(type) || checker.frontend->globals.globalScope->lookupType(type) || !taken.insert(type).second) type += "_";
            waiting.push_back(name);
            return found->second = type;
        }

        // A type from a script, as it is called in this one.
        std::string written(const std::string& type, bool is_own)
        {
            std::string result;
            for (size_t at = 0; at < type.size();)
            {
                if (type[at] == kScriptMark)
                {
                    size_t end = type.find(kScriptMark, at + 1);
                    const std::string& name = type_of(type.substr(at + 1, end - at - 1));
                    result += name.empty() ? kAny : name + "?";
                    at = end + 1;
                }
                else if (is_word(type[at]))
                {
                    size_t end = at;
                    while (end < type.size() && is_word(type[end])) end++;
                    std::string word = type.substr(at, end - at);
                    if (!is_own && script.own_types.count(word)) return kAny; // This script means another type by that name
                    result += word;
                    at = end;
                }
                else result += type[at++];
            }
            return result;
        }

        Described written(const Described& from, bool is_own)
        {
            Described result;
            result.open = from.open;
            for (const auto& [name, type] : from.fields) result.fields[name] = written(type, is_own);
            for (const auto& [name, type] : from.methods) result.methods[name] = written(type, is_own);
            return result;
        }

        std::string declare()
        {
            std::string declared;
            for (size_t i = 0; i < waiting.size(); i++)
            {
                // Which of several scripts with one name it is can't be told, so each has what any of them does.
                std::string name = waiting[i];
                Described all;
                for (const std::string& path : checker.named[name])
                {
                    const Described* one = checker.describe_script(path);
                    if (!one) continue;
                    Described has = written(*one, false);
                    all.open |= has.open;
                    for (const auto& [member, type] : has.fields) add_field(all.fields, member, type);
                    for (const auto& [member, type] : has.methods) add_field(all.methods, member, type);
                }
                for (const auto& [member, _] : all.methods)
                    if (all.fields.count(member)) { all.fields.erase(member); all.methods[member] = kAny; }
                declared += checker.declare_self(types[name], all);
            }
            return declared;
        }
    };

    void prepare(const std::string& name, const std::string& source, const std::string& properties, Prepared& out)
    {
        out.source = source;

        Analysis script;
        analyze(name, source, properties, script);
        for (const HotComment& comment : script.parsed.hotcomments)
            if (comment.header && (comment.content == "strict" || comment.content == "nonstrict" || comment.content == "nocheck")) explicit_modes.insert(name);
        AstStatBlock* root = script.parsed.root;
        if (!root || root->body.size == 0) return;

        std::string declared;
        Gotten gotten{*this, name, script, out, {}, {}, {}};
        if (script.is_script)
        {
            out.script = script.script->name.value;
            // Named after the script, as errors show it. The checker's types and values have separate names.
            out.self = out.script;
            while (script.own_types.count(out.self) || frontend->globals.globalScope->lookupType(out.self)) out.self += "_";

            Described self;
            self.open = script.open;
            self.fields = script.fields;
            for (AstStatFunction* method : script.methods) self.methods[method->name->as<AstExprIndexName>()->index.value] = kAny;
            declared = declare_self(out.self, gotten.written(self, true));
            prepare_methods(script, out);
        }

        // `getscript(self, "Health")` becomes `getscript__Health(self, "Health")`, which gives that script.
        FindGotten calls;
        if (!own_globals[name].count("getscript")) root->visit(&calls);
        std::set<std::string> functions;
        for (const auto& [end, asked] : calls.found)
            if (const std::string& type = gotten.type_of(asked); !type.empty())
            {
                out.insertions.push_back({end, kGotten + type});
                functions.insert(type);
            }
        declared += gotten.declare();
        for (const std::string& type : functions) declared += "declare function " + ("getscript" + (kGotten + type)) + "(target: any, name: string): " + type + "? ";

        if (!declared.empty()) out.insertions.push_back({root->body.data[0]->location.begin, declared});
        std::stable_sort(out.insertions.begin(), out.insertions.end(), [](const Insertion& a, const Insertion& b) { return a.at < b.at; });
        apply(out, source);
    }

    const std::string kGotten = "__"; // Between getscript and the type it gives

    // Has the functions of a script take a self with its type.
    void prepare_methods(const Analysis& script, Prepared& out)
    {
        for (AstStatFunction* method : script.methods)
        {
            std::string member = method->name->as<AstExprIndexName>()->index.value, takes;
            auto callback = callbacks.find(member);
            for (AstLocal* argument : method->func->args)
            {
                if (argument == method->func->args.data[0] && callback != callbacks.end() && !callback->second.empty() && !argument->annotation)
                    takes += std::string(argument->name.value) + ": " + callback->second;
                else takes += std::string(takes.empty() ? "" : ", ") + argument->name.value;
            }
            if (method->func->vararg) takes += takes.empty() ? "..." : ", ...";
            out.methods[member] = member + "(" + takes + ")";
        }

        for (AstStatFunction* method : script.methods)
        {
            AstExprIndexName* index = method->name->as<AstExprIndexName>();
            AstExprFunction* function = method->func;
            if (!function->self || !function->argLocation) continue;

            // `Script:Name(` becomes `Script.Name(self: any, ` with a typed self inside. Another script may call it with its
            // own self, as one does with the script it is based on.
            Position open_paren = function->argLocation->begin;
            out.insertions.push_back({{open_paren.line, open_paren.column + 1}, std::string("self: any") + (function->args.size > 0 || function->vararg ? ", " : "")});
            out.insertions.push_back({function->body->location.begin, " local self: " + out.self + " = self "});
            colons.push_back(index->opPosition);

            auto callback = callbacks.find(index->index.value);
            if (callback != callbacks.end() && !callback->second.empty() && function->args.size > 0 && !function->args.data[0]->annotation)
                out.insertions.push_back({function->args.data[0]->location.end, ": " + callback->second});
        }
    }

    std::vector<Position> colons;

    void apply(Prepared& out, const std::string& source)
    {
        std::vector<size_t> starts{0};
        for (size_t i = 0; i < source.size(); i++)
            if (source[i] == '\n') starts.push_back(i + 1);

        std::string text = source;
        for (Position colon : colons) text[starts[colon.line] + colon.column] = '.';
        colons.clear();

        out.source.clear();
        size_t from = 0;
        for (const Insertion& insertion : out.insertions)
        {
            size_t at = starts[insertion.at.line] + insertion.at.column;
            out.source.append(text, from, at - from);
            out.source += insertion.text;
            from = at;
        }
        out.source.append(text, from, std::string::npos);
    }

    // Extern types can't be declared with a type to read and another to set, nor with a name that isn't an identifier. So a
    // property that can be set has a second one, named with a prefix, that says what to: `true` for just what it reads as.
    void finish_definitions(const std::unordered_map<std::string, std::string>& names)
    {
        const std::string prefix = "__set_";
        for (auto& [name, binding] : frontend->globals.globalScope->exportedTypeBindings)
        {
            ExternType* type = getMutable<ExternType>(follow(binding.type));
            if (!type || type->definitionModuleName != "@prowl") continue;
            if (name.size() > class_suffix.size() && name.compare(name.size() - class_suffix.size(), class_suffix.size(), class_suffix) == 0) classes.insert(type);
            type_names[type] = name;
            if (names.count(name)) hidden_types.insert(name);
            for (auto it = type->props.begin(); it != type->props.end();)
            {
                if (it->first.compare(0, prefix.size(), prefix) == 0) { ++it; continue; }
                auto set = type->props.find(prefix + it->first);
                if (set == type->props.end()) it->second.writeTy = std::nullopt;
                else if (const SingletonType* same = get<SingletonType>(follow(*set->second.readTy)); !same || !get<BooleanSingleton>(same)) it->second.writeTy = set->second.readTy;
                ++it;
            }
            for (auto it = type->props.begin(); it != type->props.end();)
                it = it->first.compare(0, prefix.size(), prefix) == 0 ? type->props.erase(it) : std::next(it);
            if (auto shown = names.find(name); shown != names.end()) type->name = shown->second;
        }
    }

    static std::unordered_map<std::string, std::string> read_lines(const char* text)
    {
        std::unordered_map<std::string, std::string> result;
        std::istringstream lines(text);
        for (std::string line; std::getline(lines, line);)
            if (size_t colon = line.find(':'); colon != std::string::npos) result[line.substr(0, colon)] = line.substr(colon + 1);
        return result;
    }

    bool load(const char* definitions, const char* base, const char* callback_types, const char* names)
    {
        self_base = base;
        callbacks = read_lines(callback_types);

        unfreeze(frontend->globals.globalTypes);
        registerBuiltinGlobals(*frontend, frontend->globals);
        bool loaded = declare(definitions);
        if (loaded) finish_definitions(read_lines(names));
        freeze(frontend->globals.globalTypes);
        return loaded;
    }

    // Frontend::loadDefinitionFile also checks the definitions against themselves and copies them, which takes it half a
    // minute for as many as the engine has. The program that writes them is trusted to get them right.
    bool declare(const char* definitions)
    {
        SourceModule source;
        source.name = source.humanReadableName = "@prowl";
        source.mode = Mode::Definition;
        ParseOptions options;
        options.allowDeclarationSyntax = true;
        ParseResult parsed = Parser::parse(definitions, strlen(definitions), *source.names, *source.allocator, options);
        source.root = parsed.root;
        for (const ParseError& found : parsed.errors) error += std::to_string(found.getLocation().begin.line + 1) + ": " + found.getMessage() + "\n";
        if (!parsed.errors.empty()) return false;

        GlobalTypes& globals = frontend->globals;
        NotNull<BuiltinTypes> builtins = frontend->builtinTypes;
        NotNull<InternalErrorReporter> ice{&frontend->iceHandler};
        NotNull<ModuleResolver> resolver{&frontend->moduleResolver};
        definition_module = std::make_shared<Module>();
        definition_module->checkedInNewSolver = true;
        definition_module->name = definition_module->humanReadableName = source.name;
        definition_module->mode = Mode::Definition;
        definition_module->internalTypes.owningModule = definition_module->interfaceTypes.owningModule = definition_module.get();
        definition_module->allocator = source.allocator;
        definition_module->names = source.names;
        definition_module->root = source.root;

        TypeCheckLimits limits;
        DataFlowGraph flow = DataFlowGraphBuilder::build(source.root, NotNull{&definition_module->defArena}, NotNull{&definition_module->keyArena}, ice);
        UnifierSharedState unifier{ice};
        Normalizer normalizer{&definition_module->internalTypes, builtins, NotNull{&unifier}, SolverMode::New};
        TypeFunctionRuntime functions{ice, NotNull{&limits}};
        ConstraintGenerator generator{definition_module, NotNull{&normalizer}, NotNull{&functions}, resolver, builtins, ice, globals.globalScope,
            globals.globalTypeFunctionScope, [](const ModuleName&, const ScopePtr&) {}, nullptr, NotNull{&flow}, {}};
        ConstraintSet constraints = generator.run(source.root);
        ErrorVec errors = std::move(constraints.errors);
        ConstraintSolver solver{NotNull{&normalizer}, NotNull{&functions}, definition_module, resolver, {}, nullptr, NotNull{&flow}, limits, std::move(constraints)};
        solver.run();
        errors.insert(errors.end(), solver.errors.begin(), solver.errors.end());
        for (const TypeError& found : errors) error += std::to_string(found.location.begin.line + 1) + ": " + toString(found) + "\n";
        if (!error.empty()) return false;

        for (const auto& [name, type] : definition_module->declaredGlobals)
        {
            persist(type);
            globals.globalScope->bindings[globals.globalNames.names->getOrAdd(name.c_str())] = {type, Location(), false, {}, std::nullopt};
        }
        for (const auto& [name, type] : generator.scopes.front().second->exportedTypeBindings)
        {
            persist(type.type);
            globals.globalScope->exportedTypeBindings[name] = type;
        }
        return true;
    }

    bool of_engine_or_other_file(TypeId type, const ModuleName& module)
    {
        type = follow(type);
        if (get<ExternType>(type) || get<PrimitiveType>(type) || get<SingletonType>(type)) return true;
        if (const TableType* table = get<TableType>(type)) return type->persistent || (!table->definitionModuleName.empty() && table->definitionModuleName != module);
        if (const IntersectionType* parts = get<IntersectionType>(type))
            return std::any_of(begin(parts), end(parts), [&](TypeId part) { return of_engine_or_other_file(part, module); });
        return false;
    }

    // Overloads are told apart by every argument, so one that isn't known can rule the right one out.
    bool arguments_certain(const TypeError& error)
    {
        SourceModule* source = frontend->getSourceModule(error.moduleName);
        ModulePtr module = frontend->moduleResolver.getModule(error.moduleName);
        if (!source || !module) return false;
        FindCall visitor(error.location);
        source->root->visit(&visitor);
        if (!visitor.found) return false;
        for (AstExpr* argument : visitor.found->args)
        {
            const TypeId* type = module->astTypes.find(argument);
            if (type && !is_certain(*type)) return false;
        }
        return true;
    }

    // Most scripts say nothing of types, and the strict checker faults plenty in them that runs well. Unless a script asks
    // for a mode, only what is sure to go wrong is reported.
    bool is_sure(const TypeError& error)
    {
        if (auto e = get<UnknownSymbol>(error)) return !own_globals[error.moduleName].count(e->name);
        if (get<UnknownRequire>(error) || get<SyntaxError>(error) || get<ModuleHasCyclicDependency>(error)) return true;
        if (auto e = get<UnknownProperty>(error)) return of_engine_or_other_file(e->table, error.moduleName);
        if (auto e = get<UnknownPropButFoundLikeProp>(error)) return of_engine_or_other_file(e->table, error.moduleName);
        if (auto e = get<CannotExtendTable>(error)) return of_engine_or_other_file(e->tableType, error.moduleName);
        if (auto e = get<PropertyAccessViolation>(error)) return of_engine_or_other_file(e->table, error.moduleName);
        if (auto e = get<TypeMismatch>(error)) return !isNil(follow(e->wantedType)) && !is_unsure(e->wantedType) && is_certain(e->givenType) && !(has_table(e->wantedType) && has_table(e->givenType));
        if (auto e = get<CannotCallNonFunction>(error)) return is_certain(e->ty);
        if (auto e = get<NotATable>(error)) return is_certain(e->ty);
        if (auto e = get<CountMismatch>(error)) return e->context == CountMismatch::Arg && arguments_certain(error);
        if (get<MultipleNonviableOverloads>(error)) return arguments_certain(error);
        if (auto e = get<GenericError>(error)) return e->message.compare(0, 11, "No overload") == 0 && arguments_certain(error);
        if (auto e = get<UninhabitedTypeFunction>(error))
        {
            const TypeFunctionInstanceType* function = get<TypeFunctionInstanceType>(follow(e->ty));
            return function && std::all_of(function->typeArguments.begin(), function->typeArguments.end(), is_certain);
        }
        return false;
    }

    static const ExternType* extern_of(TypeId type)
    {
        type = follow(type);
        if (const IntersectionType* parts = get<IntersectionType>(type))
            for (TypeId part : parts)
                if (const ExternType* found = get<ExternType>(follow(part))) return found;
        return get<ExternType>(type);
    }

    static size_t distance(const std::string& a, const std::string& b)
    {
        std::vector<size_t> row(b.size() + 1);
        for (size_t j = 0; j <= b.size(); j++) row[j] = j;
        for (size_t i = 1; i <= a.size(); i++)
        {
            size_t diagonal = row[0];
            row[0] = i;
            for (size_t j = 1; j <= b.size(); j++)
            {
                size_t above = row[j];
                bool swapped = i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1];
                row[j] = std::min({above + 1, row[j - 1] + 1, diagonal + (tolower(a[i - 1]) == tolower(b[j - 1]) || swapped ? 0 : 1)});
                diagonal = above;
            }
        }
        return row[b.size()];
    }

    // The same words as when the mistake is met while running.
    static std::string missing(const ExternType* type, const std::string& name)
    {
        if (lookupExternTypeProp(type, name)) return type->name + "." + name + " can't be set";
        std::string best;
        size_t nearest = std::min<size_t>(3, name.size() / 2 + 1);
        for (const ExternType* at = type; at; at = at->parent ? get<ExternType>(follow(*at->parent)) : nullptr)
            for (const auto& [candidate, _] : at->props)
                if (size_t far = candidate.compare(0, 2, "__") == 0 ? nearest : distance(name, candidate); far < nearest) { nearest = far; best = candidate; }
        return type->name + " has no " + name + (best.empty() ? "" : ". Did you mean " + best + "?");
    }

    std::string describe(const TypeError& error)
    {
        TypeId type = nullptr;
        std::string name;
        if (auto e = get<UnknownProperty>(error)) { type = e->table; name = e->key; }
        else if (auto e = get<UnknownPropButFoundLikeProp>(error)) { type = e->table; name = e->key; }
        else if (auto e = get<CannotExtendTable>(error); e && e->context == CannotExtendTable::Property) { type = e->tableType; name = e->prop; }
        else if (auto e = get<PropertyAccessViolation>(error)) { type = e->table; name = e->key; }
        if (const ExternType* found = type ? extern_of(type) : nullptr) return missing(found, name);
        if (auto e = get<TypeMismatch>(error))
        {
            // The options of a union are the type wanted, then what converts to it.
            TypeId wanted = follow(e->wantedType);
            if (const UnionType* options = get<UnionType>(wanted); options && extern_of(options->options.front())) wanted = options->options.front();
            return "Expected this to be " + toString(wanted) + ", but got " + toString(e->givenType);
        }
        if (auto e = get<UnknownSymbol>(error)) return "There is nothing called " + e->name;
        if (auto e = get<UnknownRequire>(error)) return "There is no script at " + e->modulePath;
        return toString(error, TypeErrorToStringOptions{this});
    }

    // Text without what was added to the name of getscript.
    static std::string plain(std::string text)
    {
        const std::string name = "getscript";
        for (size_t at = 0; (at = text.find(name + "__", at)) != std::string::npos;)
        {
            size_t end = at += name.size();
            while (end < text.size() && is_word(text[end])) end++;
            text.erase(at, end - at);
        }
        return text;
    }

    // The engine's types are each a mix of two in the definitions, which says nothing to someone reading an error.
    static std::string tidy(std::string message)
    {
        message = plain(message);
        const std::string noise = "LuauClass<", mix = " & ";
        for (size_t at = 0; (at = message.find(noise, at)) != std::string::npos;)
        {
            size_t end = at + noise.size();
            for (int depth = 1; end < message.size() && depth > 0; end++) depth += message[end] == '<' ? 1 : message[end] == '>' ? -1 : 0;
            if (at >= mix.size() && message.compare(at - mix.size(), mix.size(), mix) == 0) message.erase(at -= mix.size(), end - at);
            else if (message.compare(end, mix.size(), mix) == 0) message.erase(at, end + mix.size() - at);
            else at = end;
        }
        return message;
    }

    void report(const ModuleName& module, Location where, bool is_syntax, const std::string& message)
    {
        auto source = prepared.find(module);
        if (source != prepared.end()) where = {source->second.original(where.begin), source->second.original(where.end)};
        host.report(module.c_str(), int(where.begin.line) + 1, int(where.begin.column) + 1, int(where.end.line) + 1, int(where.end.column) + 1, is_syntax, message.c_str());
    }

    // A type that refers to itself with other parameters than its own has no type there. Luau notes each place in the scope
    // it is in, but says nothing of one inside a function with parameters of its own. Only those before a place are told of.
    void check_recursive_types(const std::string& name, Position before)
    {
        SourceModule* source = frontend->getSourceModule(name);
        ModulePtr module = frontend->moduleResolver.getModule(name);
        if (!source || !module || source->mode == Mode::NoCheck) return;

        std::map<Position, std::pair<Location, std::string>> places;
        for (const auto& [_, scope] : module->scopes)
            for (const auto& [type, at] : scope->invalidTypeAliases)
                if (at.end <= before) places[at.begin] = {at, type};

        for (const auto& [_, place] : places)
        {
            const auto& [at, type] = place;
            FindAlias visitor(at);
            source->root->visit(&visitor);
            report(name, at, false, visitor.hidden.empty()
                ? type + " refers to itself here with other types than its own parameters, which Luau can't work out, so this has no type"
                : "This " + visitor.hidden + " is the function's own, not the one of " + type + ", so Luau can't work out the type. Remove " + visitor.hidden + " from the <> before the function's parameters");
        }
    }

    // Forgets what is known of a module, and of the scripts that got it.
    void changed(const std::string& module)
    {
        const char* extra = nullptr;
        std::string name = stem(module);
        if (host.read(module.c_str(), &extra)) named[name].insert(module);
        else if (auto found = named.find(name); found != named.end() && found->second.erase(module) && found->second.empty()) named.erase(found);
        described.erase(module);
        frontend->markDirty(module);
        for (const auto& [other, script] : prepared)
            if (script.asked.count(name)) frontend->markDirty(other);
    }

    void check(const std::string& name)
    {
        CheckResult result = frontend->check(name);

        // What follows a mistake in how a module is written is guessed at, so nothing else said of it is sure.
        std::set<std::string> unreadable;
        Position readable{~0u, ~0u};
        for (const TypeError& found : result.errors)
            if (get<SyntaxError>(found))
            {
                unreadable.insert(found.moduleName);
                if (found.moduleName == name) readable = std::min(readable, found.location.begin);
            }
        check_recursive_types(name, readable);
        for (size_t i = 0; i < result.errors.size(); i++)
        {
            const TypeError& found = result.errors[i];
            // An error's details can follow it as one of their own.
            bool is_syntax = get<SyntaxError>(found) != nullptr;
            if (!is_syntax && unreadable.count(found.moduleName)) continue;
            std::string details;
            if (i + 1 < result.errors.size())
                if (auto extra = get<ExtraInformation>(result.errors[i + 1])) { details = "\n" + extra->message; i++; }
            if (get<RecursiveRestraintViolation>(found) && found.moduleName == name) continue;
            if (get<ExtraInformation>(found) || (!explicit_modes.count(found.moduleName) && !is_sure(found))) continue;

            report(found.moduleName, found.location, is_syntax, tidy(describe(found) + details));
        }
        for (const ModuleName& late : result.timeoutHits)
            host.report(late.c_str(), 1, 1, 1, 1, 0, "This script is too complex to check, so mistakes in it may not be shown");
    }

    static std::string show(TypeId type)
    {
        return tidy(toString(type));
    }

    static std::string show(TypePackId pack)
    {
        auto [head, tail] = flatten(pack);
        if (head.size() == 1 && !tail) return show(head[0]);
        std::string result;
        for (TypeId type : head) result += (result.empty() ? "" : ", ") + show(type);
        if (tail) result += (result.empty() ? "" : ", ") + tidy(toString(*tail));
        return head.empty() && !tail ? "" : "(" + result + ")";
    }

    // The functions a type is, when it is nothing else.
    static std::vector<const FunctionType*> functions(TypeId type)
    {
        type = follow(type);
        if (const FunctionType* function = get<FunctionType>(type)) return {function};
        std::vector<const FunctionType*> found;
        if (const IntersectionType* parts = get<IntersectionType>(type))
            for (TypeId part : parts)
            {
                const FunctionType* function = get<FunctionType>(follow(part));
                if (!function) return {};
                found.push_back(function);
            }
        return found;
    }

    // The definitions end some lists of overloads with one that lets anything through.
    static bool is_catch_all(const FunctionType* function)
    {
        std::vector<TypeId> gives = flatten(function->retTypes).first;
        return flatten(function->argTypes).second && gives.size() == 1 && get<AnyType>(follow(gives[0]));
    }

    // The engine's take the object they are called on as anything, and a script's as self.
    static bool takes_object(const FunctionType* function)
    {
        std::vector<TypeId> head = flatten(function->argTypes).first;
        bool is_named = !function->argNames.empty() && function->argNames[0];
        return !head.empty() && get<AnyType>(follow(head[0])) && (!is_named || function->argNames[0]->name == "self");
    }

    // What a parameter of one of the engine's functions is, without what converts to it.
    static std::string show_wanted(TypeId type)
    {
        std::string result;
        if (const UnionType* options = get<UnionType>(follow(type)))
        {
            auto wanted = std::find_if(begin(options), end(options), [](TypeId option) { return !isNil(follow(option)); });
            result = wanted == end(options) ? "nil" : show(*wanted) + (isOptional(type) ? "?" : "");
        }
        else result = show(type);

        const std::string as_value = "LuauClass<";
        if (size_t at = result.find(as_value); at != std::string::npos)
            if (size_t close = result.find('>', at); close != std::string::npos) result = result.substr(0, at) + "class " + result.substr(at + as_value.size(), close - at - as_value.size()) + result.substr(close + 1);
        return result;
    }

    static std::string signature(const std::string& name, const FunctionType* function, bool is_method, bool of_engine)
    {
        auto [head, tail] = flatten(function->argTypes);
        std::string takes;
        for (size_t i = is_method ? 1 : 0; i < head.size(); i++)
        {
            if (!takes.empty()) takes += ", ";
            if (i < function->argNames.size() && function->argNames[i]) takes += function->argNames[i]->name + ": ";
            takes += of_engine ? show_wanted(head[i]) : show(head[i]);
        }
        if (tail) takes += (takes.empty() ? "" : ", ") + tidy(toString(*tail));
        std::string gives = show(function->retTypes);
        return name + "(" + takes + ")" + (gives.empty() ? "" : ": " + gives);
    }

    void suggest_function(const std::string& name, std::vector<const FunctionType*> overloads, bool is_method, bool of_engine)
    {
        const size_t most = 8;
        if (overloads.size() > 1)
        {
            overloads.erase(std::remove_if(overloads.begin(), overloads.end(), is_catch_all), overloads.end());
        }
        std::string text;
        for (size_t i = 0; i < overloads.size() && i < most; i++) text += (i > 0 ? "\n" : "") + signature(name, overloads[i], is_method, of_engine);
        if (overloads.size() > most) text += "\n-- and " + std::to_string(overloads.size() - most) + " more";
        std::string gives = overloads.empty() ? "" : show(overloads[0]->retTypes);
        host.suggest(name.c_str(), PA_FUNCTION, is_method, gives.c_str(), text.c_str());
    }

    void suggest_value(const std::string& name, TypeId type, PaKind kind, bool is_method = false, bool of_engine = false)
    {
        type = follow(type);
        if (std::vector<const FunctionType*> overloads = functions(type); !overloads.empty()) return suggest_function(name, overloads, is_method, of_engine);
        if (const ExternType* found = extern_of(type); found && classes.count(found)) return host.suggest(name.c_str(), PA_CLASS, 0, "", found->name.c_str());

        const std::string event = "LuauEvent<";
        std::string shown = show(type);
        if (shown.compare(0, event.size(), event) == 0 && shown.back() == '>')
        {
            kind = PA_EVENT;
            shown = shown.substr(event.size(), shown.size() - event.size() - 1);
        }
        host.suggest(name.c_str(), kind, 0, shown.c_str(), (name + ": " + shown).c_str());
    }

    // Whether what is read from a type is on the script itself, by its own name or as self.
    bool is_script(const ModuleName& module, AstExpr* expr, TypeId type)
    {
        const ExternType* found = extern_of(type);
        if (found) return found->definitionModuleName == module && found->name == prepared[module].self;
        AstLocal* local = local_of(expr);
        return local && !prepared[module].script.empty() && prepared[module].script == local->name.value;
    }

    // Everything that can be written at a position, for the host to narrow down by what already is.
    void complete(const ModuleName& name, Position at)
    {
        frontend->check(name);
        const Prepared& source = prepared[name];
        AutocompleteResult result = autocomplete(*frontend, name, source.changed(at),
            [](std::string, std::optional<const ExternType*>, std::optional<std::string>) { return std::nullopt; });

        AstExprIndexName* index = result.ancestry.empty() ? nullptr : result.ancestry.back()->as<AstExprIndexName>();
        ModulePtr module = frontend->moduleResolver.getModule(name);
        const TypeId* owner = index && module ? module->astTypes.find(index->expr) : nullptr;
        bool of_script = owner && is_script(name, index->expr, *owner), with_colon = index && index->op == ':';

        for (const auto& [label, entry] : result.entryMap)
        {
            if (label.compare(0, 2, "__") == 0) continue;
            switch (entry.kind)
            {
            case AutocompleteEntryKind::Property:
            {
                if (auto method = source.methods.find(label); of_script && method != source.methods.end())
                {
                    host.suggest(label.c_str(), PA_FUNCTION, 1, "", method->second.c_str());
                    break;
                }
                if (!entry.type) break;
                std::vector<const FunctionType*> overloads = functions(*entry.type);
                const ExternType* type = entry.containingExternType.value_or(nullptr);
                bool is_method = type ? !classes.count(type) && !overloads.empty() && takes_object(overloads[0]) : with_colon && !overloads.empty();
                // Only a function can follow a colon.
                if (with_colon && (type ? !is_method : entry.wrongIndexType)) break;
                suggest_value(label, *entry.type, PA_VALUE, is_method, type != nullptr);
                break;
            }
            case AutocompleteEntryKind::Binding:
                if (plain(label) != label) break;
                if (entry.type) suggest_value(label, *entry.type, PA_LOCAL);
                break;
            case AutocompleteEntryKind::Keyword:
                host.suggest(label.c_str(), PA_KEYWORD, 0, "", label.c_str());
                break;
            case AutocompleteEntryKind::Type:
                if (!hidden_types.count(label) && label.compare(0, 4, "Luau") != 0) host.suggest(label.c_str(), PA_TYPE, 0, "", label.c_str());
                break;
            case AutocompleteEntryKind::String:
            case AutocompleteEntryKind::HotComment:
                host.suggest(label.c_str(), PA_TEXT, 0, "", label.c_str());
                break;
            default: // Whole functions, and paths to require, which Luau leaves to the host
                break;
            }
        }
    }

    // What the name at a position is, if there is one.
    void describe(const ModuleName& name, Position at)
    {
        frontend->check(name);
        const Prepared& source = prepared[name];
        SourceModule* parsed = frontend->getSourceModule(name);
        ModulePtr module = frontend->moduleResolver.getModule(name);
        if (!parsed || !module) return;

        ExprOrLocal found = findExprOrLocalAtPosition(*parsed, source.changed(at, true));
        if (AstLocal* local = found.getLocal())
        {
            for (const auto& [_, scope] : module->scopes)
                if (auto binding = scope->bindings.find(Symbol(local)); binding != scope->bindings.end())
                    return suggest_value(local->name.value, binding->second.typeId, PA_LOCAL);
            return;
        }

        AstExpr* expr = found.getExpr();
        const TypeId* type = expr ? module->astTypes.find(expr) : nullptr;
        if (!type) return;
        if (AstExprLocal* local = expr->as<AstExprLocal>()) return suggest_value(local->local->name.value, *type, PA_LOCAL);
        if (AstExprGlobal* global = expr->as<AstExprGlobal>()) return suggest_value(plain(global->name.value), *type, PA_LOCAL);
        AstExprIndexName* index = expr->as<AstExprIndexName>();
        const TypeId* owner = index ? module->astTypes.find(index->expr) : nullptr;
        if (!owner) return;

        std::string member = index->index.value;
        if (auto method = source.methods.find(member); method != source.methods.end() && is_script(name, index->expr, *owner))
            return host.suggest(member.c_str(), PA_FUNCTION, 1, "", method->second.c_str());
        std::vector<const FunctionType*> overloads = functions(*type);
        const ExternType* of = extern_of(*owner);
        suggest_value(member, *type, PA_VALUE, of && !classes.count(of) && !overloads.empty() && takes_object(overloads[0]), of != nullptr);
    }
};

} // namespace

PA_API int pa_abi()
{
    return 2;
}

// Null, with *error set until the next call, if the definitions are wrong.
PA_API void* pa_new(const PaHost* host, const char* definitions, const char* self_base, const char* callbacks, const char* names, const char** error)
{
    static thread_local std::string failure;
    for (FValue<bool>* flag = FValue<bool>::list; flag; flag = flag->next)
        if (strncmp(flag->name, "Luau", 4) == 0 && !isAnalysisFlagExperimental(flag->name)) flag->value = true;
    try
    {
        auto checker = std::make_unique<Checker>(*host);
        if (checker->load(definitions, self_base, callbacks, names)) return checker.release();
        failure = checker->error;
    }
    catch (const std::exception& ex)
    {
        failure = ex.what();
    }
    *error = failure.c_str();
    return nullptr;
}

PA_API void pa_free(void* checker)
{
    delete static_cast<Checker*>(checker);
}

namespace
{

// 0 if the checker itself failed, which it says of the module.
template<typename F>
int guarded(void* checker, const char* module, F work)
{
    Checker& self = *static_cast<Checker*>(checker);
    try
    {
        work(self);
        return 1;
    }
    catch (const std::exception& ex)
    {
        self.host.report(module, 1, 1, 1, 1, 0, (std::string("Luau's type checker failed: ") + ex.what()).c_str());
        return 0;
    }
}

} // namespace

// Has a module read again when it is next needed, and what requires it checked again.
PA_API void pa_changed(void* checker, const char* module)
{
    static_cast<Checker*>(checker)->changed(module);
}

// Checks a module and what it requires, reporting every mistake in them.
PA_API int pa_check(void* checker, const char* module)
{
    return guarded(checker, module, [&](Checker& self) { self.check(module); });
}

// Suggests what can be written at a position in a module. Lines and columns start at 0, and columns are in bytes.
PA_API int pa_complete(void* checker, const char* module, int line, int column)
{
    return guarded(checker, module, [&](Checker& self) { self.complete(module, {unsigned(line), unsigned(column)}); });
}

// Suggests the one thing that is at a position in a module, if it has a type.
PA_API int pa_describe(void* checker, const char* module, int line, int column)
{
    return guarded(checker, module, [&](Checker& self) { self.describe(module, {unsigned(line), unsigned(column)}); });
}
