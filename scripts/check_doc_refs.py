#!/usr/bin/env python3
"""校验 docs/core 里的引用是否还能解析到真实源码/测试符号。

像 link checker：文档点名的每个 `Sxx`、每个 `.cs` 文件，必须能在仓库里找到。
改名或删掉后文档还写着旧名字，这里就红。

只读、零依赖、非零退出。不读实现逻辑、不跑测试、不评分。

防的是「引用漂移」——文档点名的东西还在不在。
防不了「文档说的判据根本没测试」——那是语义，只能人读。
防不了「测试是假绿」——符号存在不等于断言有效。

刻意不校验「文件:行号」：行号是校准时的快照，代码一动就漂，
验它只会制造噪音；定位时用方法名搜更可靠。

**2026-12 修过一次**：旧版有三个失效点，合起来是「扫描了 0 处却说全部命中」：

1. `CATALOG` 指向 `docs/S系列-功能与验收.md`，实际在 `docs/验收文档/`；
2. `FLOW` 指向 `ApplicationTests/Flow/`，S 段早已搬到 `EndToEndTests/Segments/`；
3. 于是 `method_exists` 恒 False、`check_catalog` 早退返空，且 `total_refs == 0`
   时仍打印「全部命中」。

现在删掉 Sxx_NN 方法级核对——那套编号已废弃（S系列文档 §2 自己写明：Sxx 只表示
一次 run 的步骤，不再表示测试文件编号）。改为核对「文档点到的每一格，都有对应的
Segments 文件」，并在扫到 0 处引用时判失败：恒真的绿不是绿。
"""

import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DOCS = ROOT / "docs" / "core"
SEGMENTS = ROOT / "tests" / "AgentWorkbench.EndToEndTests" / "Segments"
SRC = ROOT / "src"
TESTS = ROOT / "tests"

# 格编号：S01 … S10。允许后面直接跟中文或标点（文档里写「(S06 四道闸)」「S08（五字段）」）。
GRID = re.compile(r"\bS(0[1-9]|10)\b")
CS = re.compile(r"`([^`\s]+\.cs)\b(?!proj)")


def find_cs(ref: str) -> list[Path]:
    # 文档用 P/ 当路径别名、Core/... 当相对 src/ 的写法；只认文件名，
    # 不解析路径前缀——校验的是「这个文件还在不在」，不是「路径写得对不对」。
    name = ref.rsplit("/", 1)[-1]
    hits = list(SRC.rglob(name)) + list(TESTS.rglob(name))
    return [p for p in hits if "obj" not in p.parts and "bin" not in p.parts]


def main() -> int:
    if not DOCS.is_dir():
        print(f"目录不存在：{DOCS}")
        return 1
    if not SEGMENTS.is_dir():
        # 目录整体搬走时这里必须响亮地红：否则「一格都找不到」会伪装成「没有一格被引用」。
        print(f"目录不存在：{SEGMENTS}")
        print("如果 S 段又搬了家，改本脚本的 SEGMENTS，不要让核对静默失效。")
        return 1

    total_refs = 0
    misses: list[str] = []

    for md in sorted(DOCS.glob("*.md")):
        lines = md.read_text(encoding="utf-8").splitlines()
        for lineno, line in enumerate(lines, 1):
            # 格编号引用
            for m in GRID.finditer(line):
                key = f"S{m.group(1)}"
                total_refs += 1
                path = SEGMENTS / f"{key}Segments.cs"
                status = "OK" if path.exists() else "MISS"
                print(f"{md.name}:{lineno}  {key} -> {path.name} {status}")
                if not path.exists():
                    misses.append(f"{md.name}:{lineno}  找不到 {path.name}")

            # .cs 文件引用
            for m in CS.finditer(line):
                name = m.group(1)
                total_refs += 1
                hits = find_cs(name)
                status = "OK" if hits else "MISS"
                short = name.rsplit("/", 1)[-1]
                print(f"{md.name}:{lineno}  {short:<30} -> {len(hits)} 处 {status}")
                if not hits:
                    misses.append(f"{md.name}:{lineno}  找不到文件 {name}")

    print(f"\n引用 {total_refs} 处")

    # 恒真的绿不是绿：一处引用都没解析到，说明正则或目录结构变了，此时说「全部命中」是撒谎。
    if total_refs == 0:
        print("0 处引用被解析——核对规则或目录结构失效，本条此刻是恒真的。")
        return 1

    if misses:
        print(f"漂移 {len(misses)} 处：")
        for miss in misses:
            print(f"  ! {miss}")
        return 1
    print("全部命中")
    return 0


if __name__ == "__main__":
    sys.exit(main())
