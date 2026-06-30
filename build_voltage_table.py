# -*- coding: utf-8 -*-
"""
基于 G933 真实完整放电曲线，重建 电压(mV) -> 电量(%) 映射表。

关键事实：
- 旧表把 满电=4186mV=100%。本次放电测试从 4037mV 开始，旧表算作 86%，
  到 3306mV (3.3V 强制关机) 结束，历时 ~16h。
- 也就是说测试只覆盖了 86% -> 0% 这段，没有覆盖 100%..87%。
- 旧表的 bug：最低只到 3537mV=1%，再低一律 0%，导致真实曲线里 3537mV 之后
  约 2.7 小时的续航被显示成 0%。

策略（混合）：
- 上段 SOC 100..87 (旧表 index 0..13) 保留不动——测试没覆盖到，沿用旧标定。
- 下段 SOC 86..1 用真实曲线重标定：电量随【使用时间】线性下降，0% 锚定 3.3V 关机点。
"""
import csv, io, sys

PATH = r"D:\Proj\logitech-battery-monitor\耳机续航测试_Logitech_G933_Gaming_Wireless_Headset_155833.csv"
SHUTDOWN = 3300            # 3.3V 强制关机 -> 0%
START_SOC = 86            # 测试起点 4037mV 在旧表中的 SOC

# 旧表上段：SOC 100..87 对应的电压阈值（index 0..13），保留不动
OLD_TOP = [4186, 4156, 4143, 4133, 4122, 4113, 4103, 4094, 4086, 4075, 4067, 4059, 4051, 4043]

rows = []
with io.open(PATH, "r", encoding="utf-8-sig") as f:
    r = csv.reader(f)
    next(r)  # header
    for line in r:
        if not line or not line[0].strip():
            continue
        rows.append((float(line[1]), int(line[3])))  # (相对秒, mV)

# 单调化：电压随时间不升（取累计最小），便于 time->voltage 稳定反查
t0 = rows[0][0]
clean, vmin = [], 10**9
for t, mv in rows:
    vmin = min(vmin, mv)
    clean.append((t - t0, vmin))

T = clean[-1][0]          # 总放电时长(秒)
print("# samples=%d  total=%.2fh  v_start=%dmV  v_end=%dmV"
      % (len(rows), T/3600.0, clean[0][1], clean[-1][1]), file=sys.stderr)

def volt_at_time(ts):
    if ts <= clean[0][0]:
        return clean[0][1]
    for i in range(1, len(clean)):
        if clean[i][0] >= ts:
            (ta, va), (tb, vb) = clean[i-1], clean[i]
            if tb == ta:
                return vb
            return va + (vb - va) * (ts - ta) / (tb - ta)
    return clean[-1][1]

# 下段：SOC 86..1，按时间线性。SOC=86 在 t=0，SOC=0 在 t=T。
# table index i -> SOC = 100 - i，与现有 MapVoltageToSoc 完全一致。
table = list(OLD_TOP)     # index 0..13 = SOC 100..87
for soc in range(START_SOC, 0, -1):           # 86,85,...,1 -> index 14..99
    ts = (1.0 - soc / float(START_SOC)) * T
    table.append(int(round(volt_at_time(ts))))

# 强制严格降序
for i in range(1, 100):
    if table[i] >= table[i-1]:
        table[i] = table[i-1] - 1
# 末档 1% 锚到略高于关机点；3.3V 以下才判 0%
if table[99] < SHUTDOWN:
    table[99] = SHUTDOWN
for i in range(98, -1, -1):
    if table[i] <= table[i+1]:
        table[i] = table[i+1] + 1

assert len(table) == 100
assert all(table[i] > table[i+1] for i in range(99)), "must be strictly descending"

# 输出 C# 数组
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
for v in (4100, 4037, 3900, 3800, 3700, 3600, 3537, 3450, 3400, 3350, 3310, 3306, 3300):
    print("# check %dmV -> %d%%" % (v, soc_of(v)), file=sys.stderr)
