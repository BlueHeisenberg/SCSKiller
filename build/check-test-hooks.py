#!/usr/bin/env python3
"""The Linux package's side of build/check-test-hooks.ps1 -Managed, with the same list (build/test-hooks.txt): reads every
PE and ELF file under <dir>. In a versioned build none may hold a SCSKILLER_TEST_ name, a listed hook, SCSKILLER_FAKE_FRAMES,
SCSKILLER_NATIVE_DIR or SCSKILLER_API (any case, ASCII or UTF-16 at either byte parity), and every upper-case SCSKILLER_ name
(a prefix ending in _ aside) must be on the release or app list. A SCSKILLER_TEST_ name on the allow list passes. SCSKiller.Core.dll must be there, and
a 0.0.0-internal[.N] version's must hold one of the list's managed names in UTF-16LE.
  python3 -I build/check-test-hooks.py <version> <dir>     (exit 1 on a hook, an unknown name or a missing Core.dll)
  python3 -I build/check-test-hooks.py --self-test
"""
import os, re, sys, tempfile

LIST = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'test-hooks.txt')
TEST_ONLY = {'SCSKILLER_FAKE_FRAMES', 'SCSKILLER_NATIVE_DIR', 'SCSKILLER_API'}
ASCII = re.compile(rb'[Ss][Cc][Ss][Kk][Ii][Ll][Ll][Ee][Rr]_[A-Za-z0-9_]+')
UTF16 = re.compile(rb'[Ss]\0[Cc]\0[Ss]\0[Kk]\0[Ii]\0[Ll]\0[Ll]\0[Ee]\0[Rr]\0_\0(?:[A-Za-z0-9_]\0)+')


def lists():
    release, hooks, managed, allowed, app = set(), set(), set(), set(), set()
    for line in open(LIST, encoding='utf-8'):
        line = line.strip()
        m = re.match(r'\S+ (SCSKILLER_[A-Z0-9_]+)', line)
        if m and m[1] in TEST_ONLY: raise SystemExit(f"check-test-hooks: '{line}': {m[1]} is test-hook only")
        m = re.fullmatch(r'(release|hook|managed) (SCSKILLER_[A-Z0-9_]+)', line)
        if m: {'release': release, 'hook': hooks, 'managed': managed}[m[1]].add(m[2])
        if re.match(r'allow\s', line):
            m = re.match(r'allow (SCSKILLER_TEST_[A-Z0-9_]+)\s+#\s*\S', line)
            if not m: raise SystemExit(f"check-test-hooks: '{line}': an allow line names one SCSKILLER_TEST_ name and its reason after #")
            allowed.add(m[1])
        if re.match(r'app\s', line):
            m = re.match(r'app (SCSKILLER_[A-Z0-9_]+)\s+#\s*\S', line)
            if not m or m[1].startswith('SCSKILLER_TEST_'): raise SystemExit(f"check-test-hooks: '{line}': an app line names one SCSKILLER_ name that isn't a test hook, and its reason after #")
            app.add(m[1])
    if not release or not hooks or not managed: raise SystemExit(f'{LIST}: no release, hook or managed names')
    return release, hooks, managed, allowed, app


def flagged(data, release, hooks, allowed, app):
    out = set()
    for raw in [m.group() for m in ASCII.finditer(data)] + [m.group().replace(b'\0', b'') for m in UTF16.finditer(data)]:
        n = raw.decode('ascii')
        u = n.upper()
        if u in allowed: continue
        if u.startswith('SCSKILLER_TEST_') or u in hooks or u in TEST_ONLY: out.add(u)
        elif n == u and not u.endswith('_') and u not in release and u not in app: out.add(f'{u} (not on the release or app list)')
    return out


def check(version, root):
    internal = re.fullmatch(r'0[.]0[.]0-internal([.][0-9]+)?', version)
    release, hooks, managed, allowed, app = lists()
    bad, count, hooked = [], 0, 0
    core = os.path.join(root, 'SCSKiller.Core.dll')
    if not os.path.isfile(core): bad.append(f'{core}: missing')
    for d, _, files in os.walk(root):
        for f in sorted(files):
            path = os.path.join(d, f)
            if os.path.islink(path) or not os.path.isfile(path): continue
            data = open(path, 'rb').read()
            if data[:2] != b'MZ' and data[:4] != b'\x7fELF': continue
            count += 1
            names = flagged(data, release, hooks, allowed, app)
            if any(not n.endswith(')') for n in names): hooked += 1
            if not internal: bad += [f'{path}: {n}' for n in sorted(names)]
            if internal and path == core and not any(n.encode('utf-16-le') in data for n in managed):
                bad.append(f'{path}: lacks the managed test hooks')
    return bad, count, hooked


def self_test():
    failed = 0
    with tempfile.TemporaryDirectory() as tmp:
        def case(what, want, version, files):
            nonlocal failed
            d = tempfile.mkdtemp(dir=tmp)
            for rel, data in files.items():
                os.makedirs(os.path.dirname(os.path.join(d, rel)), exist_ok=True)
                open(os.path.join(d, rel), 'wb').write(data)
            ok = not check(version, d)[0]
            print(('ok   ' if ok == want else 'FAIL ') + what)
            failed += ok != want
        u16 = lambda s: f' {s} '.encode('utf-16-le')
        core = b'MZ' + u16('SCSKILLER_DATA_DIR')
        hooked = core + u16('SCSKILLER_TEST_APPDATA')
        case('a release with app names only passes', True, '1.4.11', {'SCSKiller.Core.dll': core, 'native/scskiller_warm': b'\x7fELF SCSKILLER_MODE '})
        case('a missing SCSKiller.Core.dll fails', False, '1.4.11', {'scskiller.dll': core})
        case('an unlisted SCSKILLER_TEST_ name in SCSKiller.dll fails', False, '1.4.11', {'SCSKiller.Core.dll': core, 'SCSKiller.dll': b'MZ' + u16('SCSKILLER_TEST_NEW')})
        case('SCSKILLER_API in Core fails', False, '1.4.11', {'SCSKiller.Core.dll': core + u16('SCSKILLER_API')})
        case('scskiller_native_dir in ASCII in an ELF fails', False, '1.4.11', {'SCSKiller.Core.dll': core, 'SCSKiller.Ui': b'\x7fELF scskiller_native_dir '})
        case('a test name at an odd offset in libVkLayer fails', False, '1.4.11', {'SCSKiller.Core.dll': core, 'native/libVkLayer_scskiller.so': b'\x7fELF\0' + u16('SCSKILLER_TEST_STEAM_ROOT')})
        case('an upper-case name on no list fails', False, '1.4.11-beta.1', {'SCSKiller.Core.dll': core + u16('SCSKILLER_SOMETHING_NEW')})
        case('a SCSKILLER_WARM_ prefix passes', True, '1.4.11', {'SCSKiller.Core.dll': core + u16('SCSKILLER_WARM_')})
        case('a test name in a file that is neither PE nor ELF passes', True, '1.4.11', {'SCSKiller.Core.dll': core, 'notes.txt': b'SCSKILLER_TEST_APPDATA'})
        case('the allowed SCSKILLER_TEST_RECORDER passes in a release', True, '1.4.11', {'SCSKiller.Core.dll': core + u16('SCSKILLER_TEST_RECORDER')})
        case('SCSKILLER_TEST_RECORDER beside another test name fails', False, '1.4.11', {'SCSKiller.Core.dll': core + u16('SCSKILLER_TEST_RECORDER SCSKILLER_TEST_SCOPE')})
        case('an internal Core with a managed name passes', True, '0.0.0-internal.0', {'SCSKiller.Core.dll': hooked})
        case('an internal Core without one fails', False, '0.0.0-internal.0', {'SCSKiller.Core.dll': core})
        case('a hooked Core fails as a release', False, '1.4.11', {'SCSKiller.Core.dll': hooked})
    print(f'{failed} failed' if failed else 'all passed')
    return 1 if failed else 0


if __name__ == '__main__':
    if sys.argv[1:] == ['--self-test']: sys.exit(self_test())
    if len(sys.argv) != 3: sys.exit(__doc__)
    bad, count, hooked = check(sys.argv[1], sys.argv[2])
    if bad: sys.exit(f'check-test-hooks: version {sys.argv[1]} keeps test hooks, lacks them or has unknown switches:\n' + '\n'.join(bad))
    print(f'check-test-hooks: {count} PE and ELF files of {sys.argv[1]}, {hooked} with test hooks')
