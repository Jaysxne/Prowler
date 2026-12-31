// Luau's type checker with its new solver, behind a small C interface. Only the editor loads this.
//
// Luau knows nothing about what self is in `function Script:Update()`, so a script for an object is checked with small
// additions to its source: a type for self, made of the component, the script's properties and what it sets on self, and
// the types of the engine's callbacks. Positions in errors are put back to where they are in the file.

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
#include "Luau/VisitType.h"

#include <algorithm>
#include <cstring>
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
    void (*report)(const char* module, int line, int column, int end_line, int end_column, const char* message);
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
};

const char* literal_type(AstExpr* value)
{
    if (value->is<AstExprConstantNumber>()) return "number";
    if (value->is<AstExprConstantString>() || value->is<AstExprInterpString>()) return "string";
    if (value->is<AstExprConstantBool>()) return "boolean";
    return kAny;
}

void add_field(Fields& fields, const std::string& name, const char* type)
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

    explicit SelfFields(Fields& fields) : fields(fields) {}

    bool is_self(AstExpr* expr) const { return selves.count(local_of(expr)) != 0; }

    bool visit(AstStatAssign* node) override
    {
        for (size_t i = 0; i < node->vars.size; i++)
        {
            if (AstExprIndexName* index = node->vars.data[i]->as<AstExprIndexName>())
            {
                if (is_self(index->expr)) add_field(fields, index->index.value, i < node->values.size ? literal_type(node->values.data[i]) : kAny);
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

    void prepare(const std::string& name, const std::string& source, const std::string& properties, Prepared& out)
    {
        out.source = source;

        Allocator allocator;
        AstNameTable names(allocator);
        ParseResult parsed = Parser::parse(source.data(), source.size(), names, allocator, {});
        for (const HotComment& comment : parsed.hotcomments)
            if (comment.header && (comment.content == "strict" || comment.content == "nonstrict" || comment.content == "nocheck")) explicit_modes.insert(name);
        if (!parsed.root || !parsed.errors.empty() || parsed.root->body.size == 0) return;

        OwnGlobals globals(own_globals[name] = {});
        parsed.root->visit(&globals);

        // A script for an object returns a local table that has Properties or one of the engine's callbacks.
        AstStatBlock* root = parsed.root;
        AstStatReturn* last = root->body.data[root->body.size - 1]->as<AstStatReturn>();
        AstLocal* script = last && last->list.size == 1 ? local_of(last->list.data[0]) : nullptr;
        if (!script) return;

        bool is_script = !properties.empty(), open = false;
        Fields fields;
        std::vector<AstStatFunction*> methods;
        std::set<std::string> type_names;
        // The host says what each one holds, unless it couldn't run the script to find out.
        auto add_member = [&](const std::string& member, AstExpr* value)
        {
            add_field(fields, member, literal_type(value));
            if (member != "Properties") return;
            AstExprTable* table = value->as<AstExprTable>();
            if (!table) { open = true; return; }
            for (const AstExprTable::Item& item : table->items)
            {
                AstExprConstantString* key = item.key ? item.key->as<AstExprConstantString>() : nullptr;
                if (key) add_field(fields, std::string(key->value.data, key->value.size), kAny);
                else open = true;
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
            else if (AstStatTypeAlias* alias = stat->as<AstStatTypeAlias>())
                type_names.insert(alias->name.value);
        }
        if (!is_script) return;

        SelfFields visitor(fields);
        for (AstStatFunction* method : methods)
            if (method->func->self)
                visitor.selves.insert(method->func->self);
        root->visit(&visitor);
        open |= visitor.open;
        for (const auto& [field, type] : visitor.others) fields.emplace(field, type);

        std::istringstream lines(properties);
        for (std::string line; std::getline(lines, line);)
            if (size_t colon = line.find(':'); colon != std::string::npos) fields[line.substr(0, colon)] = line.substr(colon + 1);

        // Named after the script, as errors show it. The checker's types and values have separate names.
        std::string self = script->name.value;
        while (type_names.count(self) || frontend->globals.globalScope->lookupType(self)) self += "_";

        // Members of the component come from its own type, whatever the script puts in them.
        std::string declared = "declare extern type " + self + " extends " + self_base + " with ";
        for (AstStatFunction* method : methods) fields.erase(method->name->as<AstExprIndexName>()->index.value);
        const ExternType* base = nullptr;
        if (std::optional<TypeFun> found = frontend->globals.globalScope->lookupType(self_base)) base = get<ExternType>(follow(found->type));
        for (const auto& [field, type] : fields)
            if (!base || !lookupExternTypeProp(base, field)) declared += "[\"" + field + "\"]: " + type + " ";
        for (AstStatFunction* method : methods)
        {
            std::string member = method->name->as<AstExprIndexName>()->index.value;
            if (!base || !lookupExternTypeProp(base, member)) declared += "[\"" + member + "\"]: any ";
        }
        if (open) declared += "[string]: any ";
        declared += "end ";
        out.insertions.push_back({root->body.data[0]->location.begin, declared});

        for (AstStatFunction* method : methods)
        {
            AstExprIndexName* index = method->name->as<AstExprIndexName>();
            AstExprFunction* function = method->func;
            if (!function->self || !function->argLocation) continue;

            // `Script:Name(` becomes `Script.Name(self: any, ` with a typed self inside. Another script may call it with its
            // own self, as one does with the script it is based on.
            Position open_paren = function->argLocation->begin;
            out.insertions.push_back({{open_paren.line, open_paren.column + 1}, std::string("self: any") + (function->args.size > 0 || function->vararg ? ", " : "")});
            out.insertions.push_back({function->body->location.begin, " local self: " + self + " = self "});
            colons.push_back(index->opPosition);

            auto callback = callbacks.find(index->index.value);
            if (callback != callbacks.end() && !callback->second.empty() && function->args.size > 0 && !function->args.data[0]->annotation)
                out.insertions.push_back({function->args.data[0]->location.end, ": " + callback->second});
        }
        std::stable_sort(out.insertions.begin(), out.insertions.end(), [](const Insertion& a, const Insertion& b) { return a.at < b.at; });
        apply(out, source);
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

    // The engine's types are each a mix of two in the definitions, which says nothing to someone reading an error.
    static std::string tidy(std::string message)
    {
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

    void check(const std::string& name)
    {
        CheckResult result = frontend->check(name);
        for (size_t i = 0; i < result.errors.size(); i++)
        {
            const TypeError& found = result.errors[i];
            // An error's details can follow it as one of their own.
            std::string details;
            if (i + 1 < result.errors.size())
                if (auto extra = get<ExtraInformation>(result.errors[i + 1])) { details = "\n" + extra->message; i++; }
            if (get<ExtraInformation>(found) || (!explicit_modes.count(found.moduleName) && !is_sure(found))) continue;

            Location where = found.location;
            auto source = prepared.find(found.moduleName);
            if (source != prepared.end()) where = {source->second.original(where.begin), source->second.original(where.end)};
            std::string message = tidy(describe(found) + details);
            host.report(found.moduleName.c_str(), int(where.begin.line) + 1, int(where.begin.column) + 1, int(where.end.line) + 1, int(where.end.column) + 1, message.c_str());
        }
        for (const ModuleName& late : result.timeoutHits)
            host.report(late.c_str(), 1, 1, 1, 1, "This script is too complex to check, so mistakes in it may not be shown");
    }
};

} // namespace

PA_API int pa_abi()
{
    return 1;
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

// Checks a module and what it requires, reporting every mistake in them. 0 if the checker itself failed.
PA_API int pa_check(void* checker, const char* module)
{
    try
    {
        static_cast<Checker*>(checker)->check(module);
        return 1;
    }
    catch (const std::exception& ex)
    {
        static_cast<Checker*>(checker)->host.report(module, 1, 1, 1, 1, (std::string("Luau's type checker failed: ") + ex.what()).c_str());
        return 0;
    }
}
