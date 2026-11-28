/* No game or Unity code. Emulates only the exports used by this regression. */
static int calls;
static void* owner_seen;
__declspec(dllexport) void* il2cpp_domain_get(void) { return (void*)1; }
__declspec(dllexport) void** il2cpp_domain_get_assemblies(void* domain, unsigned int* count)
{ (void)domain; *count = 0; return (void**)0; }
__declspec(dllexport) int fixture_barrier_calls(void) { return calls; }
__declspec(dllexport) void* fixture_last_owner(void) { return owner_seen; }
#ifdef HAS_BARRIER
__declspec(dllexport) void il2cpp_gc_wbarrier_set_field(void* owner, void** target, void* value)
{ owner_seen = owner; *target = value; calls++; }
#endif
