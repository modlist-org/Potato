// Linux: zig cc -std=gnu17 tests/core_group.c -o /tmp/core_group && /tmp/core_group
#include "../native/c/core_group.c"
#include <assert.h>

int main(void)
{
    int ids[24], sizes[24];
    for (int i = 0; i < 24; i++) {
        ids[i] = i < 12 ? 2 : 7;
        sizes[i] = 32768;
    }
    assert(select_group(24, 12, ids, sizes) == 1);
    assert(CPU_COUNT(&group) == 12 && CPU_ISSET(12, &group) && !CPU_ISSET(0, &group));
    assert(select_group(12, 12, ids, sizes) == 0);
    assert(select_group(24, 13, ids, sizes) == 0);
    ids[12] = 2;
    assert(select_group(24, 12, ids, sizes) == 0);
    ids[12] = 7;
    sizes[12] *= 2;
    assert(select_group(24, 12, ids, sizes) == 0);

    // Restrict only this disposable test process, even on a single-cache machine.
    assert(!sched_getaffinity(0, sizeof all, &all));
    if (CPU_COUNT(&all) < 2) return 0;
    group = all;
    for (int i = 0; i < CPU_SETSIZE; i++)
        if (CPU_ISSET(i, &group)) { CPU_CLR(i, &group); break; }
    assert(threads(0) == 1 && threads(1) == 1);
    cpu_set_t check;
    assert(!sched_getaffinity(0, sizeof check, &check) && CPU_EQUAL(&check, &group));
    assert(threads(0) == 0 && threads(-1) == 1);
    assert(!sched_getaffinity(0, sizeof check, &check) && CPU_EQUAL(&check, &all));
}
