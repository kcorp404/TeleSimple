"""Generates src/TeleSimple.Core/Text/emoji-catalog.txt.

Input: Unicode's emoji-test.txt for Emoji 15.0 (plain or .gz). Emoji 15.1, 16 and 17 are added
below, so the catalogue covers everything the current Windows emoji font can draw. At runtime
TeleSimple hides entries the installed font can't render.

Format (UTF-8):
    @Group name
    1F44B<TAB>waving hand            a picker entry
    >1F44B 1F3FB<TAB>waving hand: ...  a skin-tone variant of the entry above

usage: python make_emoji_catalog.py emoji-test.txt[.gz] output.txt
"""
import gzip
import re
import sys
from collections import OrderedDict

TONES = [(0x1F3FB, 'light skin tone'), (0x1F3FC, 'medium-light skin tone'), (0x1F3FD, 'medium skin tone'),
         (0x1F3FE, 'medium-dark skin tone'), (0x1F3FF, 'dark skin tone')]
ZWJ, VS, ARROW = 0x200D, 0xFE0F, 0x27A1
MALE, FEMALE = 0x2642, 0x2640


def strip_key(seq):
    """Identity of an emoji ignoring skin tones and variation selectors."""
    key = tuple(c for c in seq if c != VS and not 0x1F3FB <= c <= 0x1F3FF)
    return COUPLE_BASES.get(key, key)


# Mixed-tone couples are spelled differently from their single-codepoint base.
COUPLE_BASES = {
    (0x1F9D1, ZWJ, 0x2764, ZWJ, 0x1F48B, ZWJ, 0x1F9D1): (0x1F48F,),
    (0x1F9D1, ZWJ, 0x2764, ZWJ, 0x1F9D1): (0x1F491,),
    (0x1F469, ZWJ, 0x1F91D, ZWJ, 0x1F468): (0x1F46B,),
    (0x1F468, ZWJ, 0x1F91D, ZWJ, 0x1F468): (0x1F46C,),
    (0x1F469, ZWJ, 0x1F91D, ZWJ, 0x1F469): (0x1F46D,),
    (0x1FAF1, ZWJ, 0x1FAF2): (0x1F91D,),
    (0x1F9D1, ZWJ, 0x1F430, ZWJ, 0x1F9D1): (0x1F46F,),
    (0x1F468, ZWJ, 0x1F430, ZWJ, 0x1F468): (0x1F46F, ZWJ, MALE),
    (0x1F469, ZWJ, 0x1F430, ZWJ, 0x1F469): (0x1F46F, ZWJ, FEMALE),
    (0x1F9D1, ZWJ, 0x1FAEF, ZWJ, 0x1F9D1): (0x1F93C,),
    (0x1F468, ZWJ, 0x1FAEF, ZWJ, 0x1F468): (0x1F93C, ZWJ, MALE),
    (0x1F469, ZWJ, 0x1FAEF, ZWJ, 0x1F469): (0x1F93C, ZWJ, FEMALE),
}


def toned(name, tone):
    return f'{name}: {tone}'


def additions():
    """(subgroup to append to, sequence, name) for Emoji 15.1, 16.0 and 17.0."""
    out = []
    add = lambda sub, seq, name: out.append((sub, tuple(seq), name))

    # --- 15.1
    add('face-neutral-skeptical', [0x1F642, ZWJ, 0x2194, VS], 'head shaking horizontally')
    add('face-neutral-skeptical', [0x1F642, ZWJ, 0x2195, VS], 'head shaking vertically')
    add('animal-bird', [0x1F426, ZWJ, 0x1F525], 'phoenix')
    add('food-fruit', [0x1F34B, ZWJ, 0x1F7E9], 'lime')
    add('food-vegetable', [0x1F344, ZWJ, 0x1F7EB], 'brown mushroom')
    add('tool', [0x26D3, VS, ZWJ, 0x1F4A5], 'broken chain')
    add('family', [0x1F9D1, ZWJ, 0x1F9D1, ZWJ, 0x1F9D2], 'family: adult, adult, child')
    add('family', [0x1F9D1, ZWJ, 0x1F9D1, ZWJ, 0x1F9D2, ZWJ, 0x1F9D2], 'family: adult, adult, child, child')
    add('family', [0x1F9D1, ZWJ, 0x1F9D2], 'family: adult, child')
    add('family', [0x1F9D1, ZWJ, 0x1F9D2, ZWJ, 0x1F9D2], 'family: adult, child, child')

    # People facing right: base, gendered, each with five skin tones.
    for cp, label in [(0x1F6B6, 'walking'), (0x1F9CE, 'kneeling'), (0x1F3C3, 'running')]:
        for gender, who in [(None, 'person'), (MALE, 'man'), (FEMALE, 'woman')]:
            name = f'{who} {label} facing right'
            for tone in [None] + TONES:
                seq = [cp] + ([tone[0]] if tone else [])
                if gender: seq += [ZWJ, gender, VS]
                seq += [ZWJ, ARROW, VS]
                add('person-activity', seq, toned(name, tone[1]) if tone else name)
    for tool, label in [(0x1F9AF, 'with white cane'), (0x1F9BC, 'in motorized wheelchair'), (0x1F9BD, 'in manual wheelchair')]:
        for cp, who in [(0x1F9D1, 'person'), (0x1F468, 'man'), (0x1F469, 'woman')]:
            name = f'{who} {label} facing right'
            for tone in [None] + TONES:
                seq = [cp] + ([tone[0]] if tone else []) + [ZWJ, tool, ZWJ, ARROW, VS]
                add('person-activity', seq, toned(name, tone[1]) if tone else name)

    # --- 16.0
    add('face-sleepy', [0x1FAE9], 'face with bags under eyes')
    add('body-parts', [0x1FAC6], 'fingerprint')
    add('plant-other', [0x1FABE], 'leafless tree')
    add('food-vegetable', [0x1FADC], 'root vegetable')
    add('musical-instrument', [0x1FA89], 'harp')
    add('tool', [0x1FA8F], 'shovel')
    add('arts & crafts', [0x1FADF], 'splatter')
    add('country-flag', [0x1F1E8, 0x1F1F6], 'flag: Sark')

    # --- 17.0
    add('face-unwell', [0x1FAEA], 'distorted face')
    add('animal-mammal', [0x1FAC8], 'hairy creature')
    add('animal-marine', [0x1FACD], 'orca')
    add('musical-instrument', [0x1FA8A], 'trombone')
    add('household', [0x1FA8E], 'treasure chest')
    add('emotion', [0x1FAEF], 'fight cloud')
    add('sky & weather', [0x1F6D8], 'landslide')
    add('person-role', [0x1F9D1, ZWJ, 0x1FA70], 'ballet dancer')
    for tone in TONES:
        add('person-role', [0x1F9D1, tone[0], ZWJ, 0x1FA70], toned('ballet dancer', tone[1]))

    # Bunny-ears people and wrestlers gained skin tones, including mixed pairs.
    for base, joiner, label, sub in [(0x1F46F, 0x1F430, 'with bunny ears', 'person-activity'), (0x1F93C, 0x1FAEF, 'wrestling', 'person-sport')]:
        for gender, who, cp in [(None, 'people', 0x1F9D1), (MALE, 'men', 0x1F468), (FEMALE, 'women', 0x1F469)]:
            name = f'{who} {label}'
            for tone in TONES:
                seq = [base, tone[0]] + ([ZWJ, gender, VS] if gender else [])
                add(sub, seq, toned(name, tone[1]))
            for a in TONES:
                for b in TONES:
                    if a is b: continue
                    add(sub, [cp, a[0], ZWJ, joiner, ZWJ, cp, b[0]], f'{name}: {a[1]}, {b[1]}')
    return out


def main(src, dst):
    opener = gzip.open if src.endswith('.gz') else open
    with opener(src, 'rt', encoding='utf-8', errors='replace') as fh:
        text = fh.read()
    groups = OrderedDict()
    group = sub = None
    for line in text.splitlines():
        if line.startswith('# group:'):
            group = line[8:].strip()
            groups.setdefault(group, OrderedDict())
        elif line.startswith('# subgroup:'):
            sub = line[11:].strip()
            groups[group].setdefault(sub, [])
        elif line and not line.startswith('#'):
            m = re.match(r'([0-9A-F ]+);\s*([\w-]+)\s*#\s*\S+\s+E[\d.]+\s+(.*)', line)
            if m and m[2] == 'fully-qualified' and group != 'Component':
                groups[group][sub].append((tuple(int(x, 16) for x in m[1].split()), m[3].strip()))
    groups.pop('Component', None)

    subs = {s: l for g in groups.values() for s, l in g.items()}
    seen = {seq for l in subs.values() for seq, _ in l}
    for target, seq, name in additions():
        if target not in subs:
            raise SystemExit(f'unknown subgroup {target}')
        if seq not in seen:
            seen.add(seq)
            subs[target].append((seq, name))

    fmt = lambda s: ' '.join(f'{c:X}' for c in s)
    bases = variants = 0
    with open(dst, 'w', encoding='utf-8', newline='\n') as out:
        for gname, g in groups.items():
            out.write(f'@{gname}\n')
            items = [e for l in g.values() for e in l]
            by_key = OrderedDict()
            for seq, name in items:
                by_key.setdefault(strip_key(seq), []).append((seq, name))
            # Variants whose base lives in another subgroup still attach to it.
            for members in by_key.values():
                members.sort(key=lambda e: any(0x1F3FB <= c <= 0x1F3FF for c in e[0]))
                out.write(f'{fmt(members[0][0])}\t{members[0][1]}\n')
                bases += 1
                for seq, name in members[1:]:
                    out.write(f'>{fmt(seq)}\t{name}\n')
                    variants += 1
    print(f'{bases} emoji + {variants} variants = {bases + variants}')


if __name__ == '__main__':
    main(sys.argv[1], sys.argv[2])
