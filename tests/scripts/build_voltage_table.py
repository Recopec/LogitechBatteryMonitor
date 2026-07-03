# -*- coding: utf-8 -*-
"""
基于多份 G933 真实放电曲线，通过归一化时间轴平均融合，重新生成电压(mV) -> 电量(%) 映射表。

支持自动扫描目录下所有的 `耳机续航测试_Logitech_G933_Gaming_Wireless_Headset_*.csv` 文件，
在归一化时间比例上进行平滑平均，以避免单次测试的过拟合与噪声。
"""
import csv
import glob
import os
import sys

# 对接点配置
V_START = 4100  # 100% 对应 4100 mV
V_SPLICE = 3600 # 对接电平 3600 mV
V_END = 3320   # 0% 对应 3320 mV

script_dir = os.path.dirname(os.path.abspath(__file__))
csv_pattern = os.path.join(os.path.dirname(script_dir), "耳机续航测试_Logitech_G933_Gaming_Wireless_Headset_*.csv")
paths = glob.glob(csv_pattern)

print(f"# Found {len(paths)} discharge curves for calibration:", file=sys.stderr)
for p in paths:
    print(f"#   - {os.path.basename(p)}", file=sys.stderr)

if not paths:
    print("Error: No CSV files found matching pattern!", file=sys.stderr)
    sys.exit(1)

def load_clean_curve(path):
    rows = []
    with open(path, 'r', encoding='utf-8-sig') as f:
        reader = csv.reader(f)
        next(reader)
        for r in reader:
            if r:
                rows.append((float(r[1]), int(r[3])))
    
    # 确保单调递减
    clean = []
    vmin = 9999
    for t, v in rows:
        vmin = min(vmin, v)
        clean.append((t, vmin))
    return clean

curves = [load_clean_curve(p) for p in paths]

def find_time_at_voltage(clean, v_target):
    for i in range(len(clean)-1):
        t1, v1 = clean[i]
        t2, v2 = clean[i+1]
        if v1 >= v_target >= v2:
            if v1 == v2:
                return t1
            return t1 + (v_target - v1) / (v2 - v1) * (t2 - t1)
    return None

def get_v_at_t(clean, target_t):
    if target_t <= clean[0][0]:
        return clean[0][1]
    if target_t >= clean[-1][0]:
        return clean[-1][1]
    for i in range(len(clean)-1):
        t1, v1 = clean[i]
        t2, v2 = clean[i+1]
        if t1 <= target_t <= t2:
            if t1 == t2:
                return v1
            return v1 + (v2 - v1) * (target_t - t1) / (t2 - t1)
    return clean[-1][1]

# 1. 提取所有覆盖高压段的曲线 (V_START -> V_SPLICE)
high_segments = []
for c in curves:
    t_start = find_time_at_voltage(c, V_START)
    t_splice = find_time_at_voltage(c, V_SPLICE)
    if t_start is not None and t_splice is not None:
        high_segments.append((c, t_start, t_splice))

# 2. 提取所有覆盖低压段的曲线 (V_SPLICE -> V_END)
low_segments = []
for c in curves:
    t_splice = find_time_at_voltage(c, V_SPLICE)
    t_end = find_time_at_voltage(c, V_END)
    if t_splice is not None and t_end is not None:
        low_segments.append((c, t_splice, t_end))

print(f"# Curves covering high-voltage: {len(high_segments)}", file=sys.stderr)
print(f"# Curves covering low-voltage: {len(low_segments)}", file=sys.stderr)

if not low_segments:
    print("Error: No curves cover the low voltage range!", file=sys.stderr)
    sys.exit(1)

# 计算各段平均时长
if not high_segments:
    # 备用方案：如果没有任何曲线完全达到 4100mV，以数据点最初时刻作为高压段起点
    print("# Warning: No curve covers full high-voltage range! Falling back to start time.", file=sys.stderr)
    T_high_avg = sum(t_splice - c[0][0] for c, t_start, t_splice in high_segments) / len(high_segments)
else:
    T_high_avg = sum(t_splice - t_start for c, t_start, t_splice in high_segments) / len(high_segments)

T_low_avg = sum(t_end - t_splice for c, t_splice, t_end in low_segments) / len(low_segments)
T_total = T_high_avg + T_low_avg

print(f"# Avg T_high={T_high_avg:.2f}s, Avg T_low={T_low_avg:.2f}s, Total T={T_total:.2f}s ({(T_total/3600):.2f}h)", file=sys.stderr)

# 获取合成曲线电压
def get_spliced_voltage(t):
    if t <= T_high_avg:
        # 高压段
        ratio = t / T_high_avg
        v_sum = 0
        for c, t_start, t_splice in high_segments:
            t_actual = t_start + ratio * (t_splice - t_start)
            v_sum += get_v_at_t(c, t_actual)
        return v_sum / len(high_segments)
    else:
        # 低压段
        t_in_low = t - T_high_avg
        ratio = t_in_low / T_low_avg
        v_sum = 0
        for c, t_splice, t_end in low_segments:
            t_actual = t_splice + ratio * (t_end - t_splice)
            v_sum += get_v_at_t(c, t_actual)
        return v_sum / len(low_segments)

# 计算 100 等分电压点
table = []
for i in range(100):
    t_step = (i / 99.0) * T_total
    v = get_spliced_voltage(t_step)
    table.append(int(round(v)))

# 强制严格单调递减
table[0] = V_START
table[99] = V_END

for i in range(1, 100):
    if table[i] >= table[i-1]:
        table[i] = table[i-1] - 1

if table[99] < V_END:
    table[99] = V_END
    for i in range(98, -1, -1):
        if table[i] <= table[i+1]:
            table[i] = table[i+1] + 1

# 输出 C# 数组格式
print("            int[] voltages = new int[] {")
for r0 in range(0, 100, 10):
    print("                " + ", ".join("%d" % v for v in table[r0:r0+10])
          + ("," if r0 + 10 < 100 else ""))
print("            };")

# 自检
def soc_of(v):
    for i in range(100):
        if v > table[i]:
            return 100 - i
    return 0

print("# \n# Verification Check:", file=sys.stderr)
for v in (4100, 4000, 3900, 3800, 3700, 3600, 3500, 3400, 3320):
    print("#   Check %dmV -> %d%%" % (v, soc_of(v)), file=sys.stderr)
