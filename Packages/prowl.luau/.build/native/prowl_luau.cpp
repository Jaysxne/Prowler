// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

// The C surface prowl.luau binds to. Luau raises errors as C++ exceptions, which must never cross a managed frame, so
// managed code only calls functions here that raise nothing (short of running out of memory), and a managed callback
// reports an error by returning a negative count, which is raised from this side.

#include "lua.h"
#include "lualib.h"
#include "luacode.h"

#include <stdlib.h>
#include <string.h>

#if defined(_WIN32)
#define PL_API extern "C" __declspec(dllexport)
#else
#define PL_API extern "C" __attribute__((visibility("default")))
#endif

// Moves whenever a function here changes, so a stale library is refused rather than corrupting memory.
#define PL_ABI 1

typedef int (*pl_Call)(lua_State* L, int id);
typedef void (*pl_Free)(lua_State* main, int slot);
typedef int (*pl_Atom)(const char* s, size_t length);

struct pl_Vm
{
    lua_State* main;
    pl_Call call;
    pl_Free free;
    pl_Atom atom;
    double deadline;
    unsigned ticks;
};

static pl_Vm* vm_of(lua_State* L) { return (pl_Vm*)lua_callbacks(L)->userdata; }

static void* allocate(void*, void* ptr, size_t, size_t nsize)
{
    if (nsize == 0) { free(ptr); return NULL; }
    return realloc(ptr, nsize);
}

static int trampoline(lua_State* L)
{
    int results = vm_of(L)->call(L, lua_tointeger(L, lua_upvalueindex(1)));
    if (results >= 0) return results;

    // Says which line of the script made the call, looking past the package's own Luau.
    lua_rawcheckstack(L, 3);
    int level = 1;
    lua_Debug info;
    while (lua_getinfo(L, level, "s", &info) && strcmp(info.short_src, "prowl.luau") == 0) level++;
    luaL_where(L, level);
    lua_insert(L, -2);
    lua_concat(L, 2);
    lua_error(L);
}

static void destroy_object(lua_State* L, void* data)
{
    pl_Vm* vm = vm_of(L);
    vm->free(vm->main, *(int*)data);
}

static int16_t make_atom(lua_State* L, const char* s, size_t length) { return (int16_t)vm_of(L)->atom(s, length); }

// Runs at every loop iteration and call, so the clock is only read now and then.
static void interrupt(lua_State* L, int gc)
{
    pl_Vm* vm = vm_of(L);
    if (gc >= 0 || vm->deadline == 0 || (++vm->ticks & 1023) != 0) return;
    if (lua_clock() < vm->deadline) return;
    lua_rawcheckstack(L, 1);
    luaL_error(L, "script ran for too long without returning or waiting");
}

PL_API int pl_abi() { return PL_ABI; }

PL_API lua_State* pl_new(pl_Call call, pl_Free free_object, pl_Atom atom, int object_tag)
{
    pl_Vm* vm = (pl_Vm*)calloc(1, sizeof(pl_Vm));
    if (!vm) return NULL;

    lua_State* L = lua_newstate(allocate, NULL);
    if (!L) { free(vm); return NULL; }

    vm->main = L;
    vm->call = call;
    vm->free = free_object;
    vm->atom = atom;

    lua_Callbacks* callbacks = lua_callbacks(L);
    callbacks->userdata = vm;
    callbacks->useratom = make_atom;
    callbacks->interrupt = interrupt;
    lua_setuserdatadtor(L, object_tag, destroy_object);
    luaL_openlibs(L);
    return L;
}

PL_API void pl_close(lua_State* L)
{
    pl_Vm* vm = vm_of(L);
    lua_close(L);
    free(vm);
}

// The state pl_new returned, from any of its threads.
PL_API lua_State* pl_main(lua_State* L) { return vm_of(L)->main; }

// Seconds from now after which running code is stopped, or 0 for no limit.
PL_API void pl_set_time_limit(lua_State* L, double seconds) { vm_of(L)->deadline = seconds > 0 ? lua_clock() + seconds : 0; }

// Freezes the standard library and the globals, which each script's environment then reads through.
PL_API void pl_sandbox(lua_State* L) { luaL_sandbox(L); }

// Compiles and loads a chunk, leaving its function on the stack, or an error message when this returns nonzero.
// env is the index of its environment table, or 0 for the globals.
PL_API int pl_load(lua_State* L, const char* chunk, const char* source, size_t length, const char* const* mutable_globals, int env)
{
    lua_CompileOptions options;
    memset(&options, 0, sizeof(options));
    options.optimizationLevel = 1;
    options.debugLevel = 1;
    options.mutableGlobals = mutable_globals;

    size_t size = 0;
    char* bytecode = luau_compile(source, length, &options, &size);
    if (!bytecode) { lua_pushstring(L, "not enough memory to compile"); return 1; }
    if (env != 0)
    {
        env = lua_absindex(L, env);
        // Lets the fast paths for the standard library be used. Safe, as every other global is compiled as mutable.
        lua_setsafeenv(L, env, 1);
    }
    int result = luau_load(L, chunk, bytecode, size, env);
    free(bytecode);
    return result;
}

static int traceback(lua_State* L)
{
    luaL_tolstring(L, 1, NULL);
    lua_pushfstring(L, "%s\n%s", lua_tostring(L, -1), lua_debugtrace(L));
    return 1;
}

// Calls the function under its arguments. On failure returns nonzero and leaves a message with a traceback.
PL_API int pl_call(lua_State* L, int nargs, int nresults)
{
    int handler = lua_gettop(L) - nargs;
    lua_rawcheckstack(L, 1);
    lua_pushcfunction(L, traceback, "traceback");
    lua_insert(L, handler);
    int status = lua_pcall(L, nargs, nresults, handler);
    lua_remove(L, handler);
    return status;
}

PL_API void pl_push_function(lua_State* L, int id, const char* name)
{
    lua_pushinteger(L, id);
    lua_pushcclosure(L, trampoline, name, 1);
}

PL_API void pl_push_object(lua_State* L, int slot, int tag) { *(int*)lua_newuserdatatagged(L, sizeof(int), tag) = slot; }

// The slot of an object pushed by pl_push_object, or -1 for anything else.
PL_API int pl_to_object(lua_State* L, int index, int tag)
{
    int* data = (int*)lua_touserdatatagged(L, index, tag);
    return data ? *data : -1;
}

PL_API int pl_check_stack(lua_State* L, int extra) { return lua_checkstack(L, extra); }
PL_API int pl_top(lua_State* L) { return lua_gettop(L); }
PL_API void pl_set_top(lua_State* L, int index) { lua_settop(L, index); }
PL_API void pl_push_value(lua_State* L, int index) { lua_pushvalue(L, index); }
PL_API void pl_remove(lua_State* L, int index) { lua_remove(L, index); }
PL_API void pl_insert(lua_State* L, int index) { lua_insert(L, index); }
PL_API int pl_type(lua_State* L, int index) { return lua_type(L, index); }

PL_API double pl_to_number(lua_State* L, int index) { return lua_tonumber(L, index); }
PL_API int pl_to_boolean(lua_State* L, int index) { return lua_toboolean(L, index); }
PL_API const float* pl_to_vector(lua_State* L, int index) { return lua_tovector(L, index); }

// Only for values that are strings already: lua_tolstring would turn a number into a string in place.
PL_API const char* pl_to_string(lua_State* L, int index, size_t* length)
{
    return lua_type(L, index) == LUA_TSTRING ? lua_tolstring(L, index, length) : NULL;
}

PL_API int pl_to_atom(lua_State* L, int index)
{
    int atom = -1;
    if (lua_type(L, index) == LUA_TSTRING) lua_tostringatom(L, index, &atom);
    return atom;
}

// The method name of the obj:Method() call being made, and its atom.
PL_API const char* pl_namecall(lua_State* L, int* atom) { return lua_namecallatom(L, atom); }

PL_API void pl_push_nil(lua_State* L) { lua_pushnil(L); }
PL_API void pl_push_number(lua_State* L, double value) { lua_pushnumber(L, value); }
PL_API void pl_push_boolean(lua_State* L, int value) { lua_pushboolean(L, value); }
PL_API void pl_push_vector(lua_State* L, float x, float y, float z) { lua_pushvector(L, x, y, z); }
PL_API void pl_push_string(lua_State* L, const char* value, size_t length) { lua_pushlstring(L, value, length); }

PL_API void pl_new_table(lua_State* L, int array, int fields) { lua_createtable(L, array, fields); }
PL_API int pl_raw_get(lua_State* L, int index) { return lua_rawget(L, index); }
PL_API int pl_raw_get_index(lua_State* L, int index, int key) { return lua_rawgeti(L, index, key); }

// Setting a field of a frozen table raises an error, so it is refused with a zero instead.
PL_API int pl_raw_set(lua_State* L, int index)
{
    if (lua_getreadonly(L, index)) { lua_pop(L, 2); return 0; }
    lua_rawset(L, index);
    return 1;
}

PL_API void pl_raw_set_index(lua_State* L, int index, int key) { lua_rawseti(L, index, key); }
PL_API int pl_length(lua_State* L, int index) { return lua_objlen(L, index); }
PL_API int pl_next(lua_State* L, int index, int iterator) { return lua_rawiter(L, index, iterator); }
PL_API int pl_set_metatable(lua_State* L, int index) { return lua_setmetatable(L, index); }

PL_API int pl_ref(lua_State* L, int index) { return lua_ref(L, index); }
PL_API void pl_unref(lua_State* L, int reference) { lua_unref(L, reference); }
PL_API int pl_push_ref(lua_State* L, int reference) { return lua_getref(L, reference); }

PL_API int pl_memory_kb(lua_State* L) { return lua_gc(L, LUA_GCCOUNT, 0); }
PL_API void pl_collect(lua_State* L) { lua_gc(L, LUA_GCCOLLECT, 0); }
