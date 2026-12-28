"""Export only test counters. Do not include endpoints, grant IDs, tickets or raw gateway logs."""
import argparse
import csv
import json
from pathlib import Path
from statistics import median

LINK = 'round side mode rate_mbps delay_ms jitter_ms loss_pct up down up_drops down_drops tcp udp exit_code'.split()
VIDEO = ('Width Height first_ms upgrade_ms decoded last_sequence quic_frames fallbacks fps freeze_ms '
         'age_p95_ms age_p99_ms inputs input_p95_ms payload_bytes discarded queue_drops forwarded_wss forwarded_udp').split()
FIELDS = LINK + ['valid'] + VIDEO
METRICS = 'decoded fps first_ms freeze_ms age_p95_ms age_p99_ms input_p95_ms'.split()


def read_samples(source):
    seen = set()
    profile = None
    for line in source:
        item = json.loads(line)
        row = {key: item[key] for key in LINK}
        key = row['round'], row['side'], row['mode']
        if (key in seen or row['side'] not in ('host', 'viewer') or row['mode'] not in ('wss', 'quic')
                or any(type(row[name]) is not int for name in LINK if name not in ('side', 'mode'))):
            raise ValueError('Duplicate or malformed sample')
        seen.add(key)
        sample = item.get('sample')
        row['valid'] = 0
        if sample:
            profile_now = tuple(row[name] for name in ('rate_mbps', 'delay_ms', 'jitter_ms', 'loss_pct')) + (
                sample['Width'], sample['Height'])
            if profile is not None and profile != profile_now:
                raise ValueError('Mixed network or picture profiles')
            profile = profile_now
            quic = row['mode'] == 'quic'
            if (row['exit_code'] or sample['mode'] != row['mode'] or sample['last_sequence'] < 180
                    or min(row['up'], row['down'], row['tcp'], sample['decoded'], sample['inputs']) <= 0
                    or (row['udp'] > 0) != quic or (sample['quic_frames'] > 0) != quic
                    or (sample['forwarded_udp'] > 0) != quic):
                raise ValueError('Unverified transport or incomplete sample')
            for name in VIDEO:
                value = sample[name]
                if value is None and name in ('discarded', 'queue_drops'):
                    continue
                if type(value) not in (int, float) or not 0 <= value < float('inf'):
                    raise ValueError('Invalid measurement')
                row[name] = round(value, 3)
            row['valid'] = 1
        yield row


def report(rows):
    for side in ('host', 'viewer'):
        pairs = {}
        for row in rows:
            if row['side'] == side and row['valid']:
                pairs.setdefault(row['round'], {})[row['mode']] = row
        matched = [pair for pair in pairs.values() if len(pair) == 2]
        for mode in ('wss', 'quic'):
            group = [pair[mode] for pair in matched]
            yield {'side': side, 'mode': mode, 'pairs': len(group),
                   **{name: round(median(sample[name] for sample in group), 3)
                      for name in METRICS if group}}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('samples', type=Path)
    parser.add_argument('output', type=Path)
    args = parser.parse_args()
    with args.samples.open(encoding='utf-8-sig') as source:
        rows = list(read_samples(source))
    with args.output.open('w', newline='', encoding='utf-8') as output:
        writer = csv.DictWriter(output, fieldnames=FIELDS, lineterminator='\n')
        writer.writeheader()
        writer.writerows(rows)
    groups = list(report(rows))
    for group in groups:
        print(json.dumps(group))
    if not all(row['valid'] for row in rows) or sum(g['pairs'] for g in groups) != len(rows) or min(g['pairs'] for g in groups) < 3:
        raise SystemExit('Incomplete comparison. Partial rows retained, only matched pairs included in medians.')


if __name__ == '__main__':
    main()
