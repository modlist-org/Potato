// Called on the main thread at play/restore. 0 = ineligible, 1 = applied, -1 = unavailable.
#define _GNU_SOURCE
#include "potato.h"

#if defined(__linux__)
#include <dirent.h>
#include <errno.h>
#include <sched.h>
#include <stdio.h>
#include <unistd.h>

static cpu_set_t all, group;

static int attribute(int cpu, const char *name)
{
    char path[128];
    snprintf(path, sizeof path, "/sys/devices/system/cpu/cpu%d/cache/index3/%s", cpu, name);
    FILE *file = fopen(path, "r");
    if (!file) return -1;
    int value;
    int read = fscanf(file, "%d", &value);
    fclose(file);
    return read == 1 ? value : -1;
}

static int select_group(int count, int least, const int *ids, const int *sizes)
{
    CPU_ZERO(&all);
    CPU_ZERO(&group);
    int width = 0;
    for (int i = 0; i < count; i++) {
        if (ids[i] < 0 || sizes[i] <= 0) return -1;
        if (sizes[i] != sizes[0]) return 0;
        CPU_SET(i, &all);
        if (ids[i] == ids[count - 1]) CPU_SET(i, &group);
        int peers = 0;
        for (int j = 0; j < count; j++) peers += ids[j] == ids[i];
        if (i && width != peers) return 0;
        width = peers;
    }
    return width >= least && width < count;
}

static int threads(int mode)
{
    DIR *dir = opendir("/proc/self/task");
    if (!dir) return -1;
    int result = 1;
    for (;;) {
        errno = 0;
        struct dirent *entry = readdir(dir);
        if (!entry) { if (errno) result = -1; break; }
        int tid = atoi(entry->d_name);
        if (!tid) continue;
        cpu_set_t current;
        if (sched_getaffinity(tid, sizeof current, &current)) {
            if (errno != ESRCH) result = -1;
            continue;
        }
        if (mode == 0) {
            if (!CPU_EQUAL(&current, &all)) { result = 0; break; }
            continue;
        }
        // Include workers that inherited the mask during play. Leave later external changes alone.
        if (!CPU_EQUAL(&current, mode > 0 ? &all : &group)) continue;
        if (sched_setaffinity(tid, sizeof current, mode > 0 ? &group : &all) && errno != ESRCH)
            result = -1;
    }
    closedir(dir);
    return result;
}

API int potato_group(int least)
{
    if (!least) return threads(-1);
    long count = sysconf(_SC_NPROCESSORS_ONLN);
    if (count < 2 * least) return 0;
    if (count > CPU_SETSIZE || count != sysconf(_SC_NPROCESSORS_CONF)) return -1;
    int ids[CPU_SETSIZE], sizes[CPU_SETSIZE];
    for (int i = 0; i < count; i++) {
        if (attribute(i, "level") != 3) return -1;
        ids[i] = attribute(i, "id");
        sizes[i] = attribute(i, "size");
    }
    int eligible = select_group(count, least, ids, sizes);
    if (eligible != 1) return eligible;
    int allowed = threads(0);
    if (allowed != 1) return allowed;
    if (threads(1) == 1) return 1;
    threads(-1);
    return -1;
}
#elif defined(__APPLE__)
#include <mach/mach.h>
#include <mach/thread_policy.h>
#include <sys/sysctl.h>

API int potato_group(int least)
{
    if (least) {
        uint64_t sharing[16] = {0};
        size_t length = sizeof sharing;
        if (sysctlbyname("hw.cacheconfig", sharing, &length, NULL, 0)) return -1;
        // No shared L3 or only one domain (including asymmetric Apple Silicon).
        if (sharing[3] < (unsigned)least || sharing[0] <= sharing[3] || sharing[0] % sharing[3]) return 0;
    }
    // Mach exposes a shared-cache hint, not processor masks. Never replace another tag.
    const integer_t tag = 0x50544f;
    thread_act_array_t list;
    mach_msg_type_number_t count;
    task_t task = mach_task_self();
    if (task_threads(task, &list, &count) != KERN_SUCCESS) return -1;
    int changed = 0, failed = 0;
    for (unsigned i = 0; i < count; i++) {
        boolean_t defaults = FALSE;
        mach_msg_type_number_t n = THREAD_AFFINITY_POLICY_COUNT;
        thread_affinity_policy_data_t policy;
        if (thread_policy_get(list[i], THREAD_AFFINITY_POLICY, (thread_policy_t)&policy, &n, &defaults) != KERN_SUCCESS)
            failed++;
        else if (policy.affinity_tag == (least ? THREAD_AFFINITY_TAG_NULL : tag)) {
            policy.affinity_tag = least ? tag : THREAD_AFFINITY_TAG_NULL;
            if (thread_policy_set(list[i], THREAD_AFFINITY_POLICY, (thread_policy_t)&policy, n) == KERN_SUCCESS)
                changed++;
            else failed++;
        }
        mach_port_deallocate(task, list[i]);
    }
    vm_deallocate(task, (vm_address_t)list, count * sizeof *list);
    if (!least) return failed ? -1 : 1;
    if (changed >= 2) return 1;
    if (changed) potato_group(0);
    return -1;
}
#endif
