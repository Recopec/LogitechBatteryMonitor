import csv
import sys

def analyze_csv(filename):
    voltages = []
    timestamps = []
    relative_times = []

    with open(filename, 'r', encoding='utf-8-sig') as f:
        reader = csv.reader(f)
        headers = next(reader)
        for row in reader:
            timestamps.append(row[0])
            relative_times.append(int(row[1]))
            voltages.append(int(row[3]))

    total_seconds = relative_times[-1]
    total_hours = total_seconds / 3600

    max_v = max(voltages)
    min_v = min(voltages)
    avg_v = sum(voltages) / len(voltages)

    # Calculate median
    sorted_v = sorted(voltages)
    n = len(sorted_v)
    if n % 2 == 0:
        median_v = (sorted_v[n//2 - 1] + sorted_v[n//2]) / 2
    else:
        median_v = sorted_v[n//2]

    # Calculate phase timing
    # Phase 1: >4.0V
    phase1_time = None
    for i, v in enumerate(voltages):
        if v <= 4000:
            phase1_time = relative_times[i]
            break

    # Phase 2: 3.7V - 4.0V
    phase2_start = phase1_time if phase1_time else 0
    phase2_time = None
    for i, v in enumerate(voltages):
        if v <= 3700:
            phase2_time = relative_times[i]
            break

    # Phase 3: 3.5V - 3.7V
    phase3_start = phase2_time if phase2_time else 0
    phase3_time = None
    for i, v in enumerate(voltages):
        if v <= 3500:
            phase3_time = relative_times[i]
            break

    # Phase 4: <3.5V
    phase4_start = phase3_time if phase3_time else 0
    phase4_time = total_seconds

    print(f"=== {filename.split('/')[-1]} ===")
    print(f"Start: {timestamps[0]}, Voltage: {voltages[0]} mV")
    print(f"End: {timestamps[-1]}, Voltage: {voltages[-1]} mV")
    print(f"Total time: {total_hours:.2f} hours ({total_seconds} seconds)")
    print(f"Max voltage: {max_v} mV")
    print(f"Min voltage: {min_v} mV")
    print(f"Average voltage: {avg_v:.1f} mV")
    print(f"Median voltage: {median_v:.1f} mV")
    print()

    # Phase analysis
    p1_h = (phase1_time / 3600) if phase1_time else 0
    p2_h = ((phase2_time - phase2_start) / 3600) if phase2_time else 0
    p3_h = ((phase3_time - phase3_start) / 3600) if phase3_time else 0
    p4_h = ((phase4_time - phase4_start) / 3600)

    print(f"Phase 1 (>4.0V): {p1_h:.2f} hours ({p1_h/total_hours*100:.1f}%)")
    print(f"Phase 2 (3.7V-4.0V): {p2_h:.2f} hours ({p2_h/total_hours*100:.1f}%)")
    print(f"Phase 3 (3.5V-3.7V): {p3_h:.2f} hours ({p3_h/total_hours*100:.1f}%)")
    print(f"Phase 4 (<3.5V): {p4_h:.2f} hours ({p4_h/total_hours*100:.1f}%)")
    print()

    # Voltage at key points
    if phase1_time:
        idx = next(i for i, t in enumerate(relative_times) if t >= phase1_time)
        print(f"Voltage at 4.0V threshold: {voltages[idx]} mV")
    if phase2_time:
        idx = next(i for i, t in enumerate(relative_times) if t >= phase2_time)
        print(f"Voltage at 3.7V threshold: {voltages[idx]} mV")
    if phase3_time:
        idx = next(i for i, t in enumerate(relative_times) if t >= phase3_time)
        print(f"Voltage at 3.5V threshold: {voltages[idx]} mV")

    # Generate voltage table array (100 points)
    voltages_sorted = sorted(voltages, reverse=True)
    # Take 100 evenly spaced points
    table = []
    for i in range(100):
        idx = int(i * (len(voltages_sorted) - 1) / 99)
        table.append(voltages_sorted[idx])

    print()
    print("C# voltage array (100 points):")
    print("int[] voltages = new int[] {")
    for i in range(0, 100, 10):
        chunk = table[i:i+10]
        print(f"    {', '.join(map(str, chunk))},")
    print("};")

if __name__ == "__main__":
    if len(sys.argv) < 2:
        print("Usage: python analyze_csv.py <csv_file>")
        sys.exit(1)

    for file in sys.argv[1:]:
        print("\n" + "="*60)
        analyze_csv(file)