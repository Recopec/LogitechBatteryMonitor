import csv

rows = []
with open(r'D:\Proj\logitech-battery-monitor\耳机续航测试_Logitech_G933_Gaming_Wireless_Headset_164449.csv', 'r', encoding='utf-8') as f:
    reader = csv.reader(f)
    header = next(reader)
    for r in reader:
        rows.append(r)

print(f"Total rows: {len(rows)}")
print(f"Header: {header}")
print(f"First: {rows[0]}")
print(f"Last: {rows[-1]}")

discharging = [r for r in rows if r[5].strip() == 'Discharging']
print(f"\nDischarging rows: {len(discharging)}")
print(f"First discharge: sec={discharging[0][1]}, v={discharging[0][3]}mV, pct={discharging[0][4]}%")
print(f"Last discharge: sec={discharging[-1][1]}, v={discharging[-1][3]}mV, pct={discharging[-1][4]}%")

total_sec = int(discharging[-1][1]) - int(discharging[0][1])
hours = total_sec / 3600
print(f"Total discharge time: {total_sec}s = {hours:.2f}h")

# Show percentage transitions
print("\n--- Percentage transitions ---")
prev_pct = None
for r in discharging:
    pct = int(r[4])
    sec = int(r[1])
    v = int(r[3])
    if prev_pct is None:
        prev_pct = pct
    if pct != prev_pct:
        elapsed = sec - int(discharging[0][1])
        print(f"  {prev_pct}% -> {pct}% at {elapsed}s ({elapsed/3600:.2f}h), {v}mV")
        prev_pct = pct

# Show voltage range at each percentage level
print("\n--- Voltage range per percentage ---")
from collections import defaultdict
pct_voltages = defaultdict(list)
for r in discharging:
    pct = int(r[4])
    v = int(r[3])
    pct_voltages[pct].append(v)

for pct in sorted(pct_voltages.keys(), reverse=True):
    vs = pct_voltages[pct]
    print(f"  {pct:3d}%: {min(vs)}-{max(vs)}mV (n={len(vs)}, avg={sum(vs)/len(vs):.0f})")

# Show first 20% region in detail
print("\n--- Detail: 100% to 20% ---")
prev_pct = None
for r in discharging:
    pct = int(r[4])
    sec = int(r[1])
    v = int(r[3])
    elapsed = sec - int(discharging[0][1])
    if prev_pct is None:
        prev_pct = pct
    if pct != prev_pct and pct >= 20:
        print(f"  {prev_pct}% -> {pct}% at {elapsed/3600:.2f}h, {v}mV")
        prev_pct = pct

# Show 20% to 0% in detail
print("\n--- Detail: 20% to 0% ---")
prev_pct = None
for r in discharging:
    pct = int(r[4])
    sec = int(r[1])
    v = int(r[3])
    elapsed = sec - int(discharging[0][1])
    if prev_pct is None:
        prev_pct = pct
    if pct != prev_pct and pct <= 20:
        print(f"  {prev_pct}% -> {pct}% at {elapsed/3600:.2f}h, {v}mV")
        prev_pct = pct