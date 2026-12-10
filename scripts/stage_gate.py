#!/usr/bin/env python3
"""阶段状态：把某一格 Sxx 的判据翻译成一行无歧义状态。

判据全部来自 dotnet test；本脚本不产生判据、不读文档、不手写状态。
用法：python scripts/stage_gate.py S01
退出码 0 = PASS，1 = BLOCKED，2 = 参数或运行错误。

**这一格的判据住在哪：** `Sxx` 现在只表示「一次 run 的第几步」，不再是测试文件编号。
`Segments/SxxSegments.cs` 是**断言帮助类**，本身没有 [Fact]；真正把它们串起来跑的是链测试。
链有三条：
- `RuntimeFlowChainTests` 的甲（免审批）与乙（走审批）；
- `CrossSystemFlowChainTests` 的丙（跨系统：挂起 → 批准 → 续跑 → 失败 → 收场 → 补偿），
  它用真 SQLite，因为存储与收场这两段在内存实现里验不出来——12-10 真跑暴露的 400/500
  正是「内存实现过了、真存储没验」的产物。

所以本脚本做两件事：

1. 先确认这一格有没有装置：在链测试源码里找 `SxxSegments.`。找不到 → BLOCKED，
   并且**点名**「本格没有装置」，不许用「0 条判据绿」含混过去。
2. 再跑全部三条链，按 TRX 判定。三条链是整个 run 的判据，任一红 → 本格 BLOCKED。

这条设计回答了原来那个 bug：旧版按 `FullyQualifiedName~S06` 过滤 ApplicationTests，
而 S 段早在重构时搬去了 EndToEndTests，于是每一格都 0 命中、永远 BLOCKED——
「找不到装置」和「装置红了」被同一个输出掩盖。
"""

from __future__ import annotations

import re
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent

# 流程格全部由这些链覆盖，所以只跑一个工程、一个过滤器。
E2E_PROJECT = ROOT / "tests" / "AgentWorkbench.EndToEndTests" / "AgentWorkbench.EndToEndTests.csproj"
CHAIN_SOURCE = ROOT / "tests" / "AgentWorkbench.EndToEndTests" / "RuntimeFlowChainTests.cs"
# 甲/乙（一次 run 的主干）与丙（跨系统链，真 SQLite）。少跑任何一条，这一格就不算有判据。
CHAIN_FILTER = "FullyQualifiedName~RuntimeFlowChainTests|FullyQualifiedName~CrossSystemFlowChainTests"

SEGMENTS = ROOT / "tests" / "AgentWorkbench.EndToEndTests" / "Segments"


def local(tag: str) -> str:
    return tag.rsplit("}", 1)[-1]


def read_trx(path: Path) -> tuple[dict[str, str], list[str], list[str]]:
    """返回 (计数, 失败用例, 未执行用例)。

    未执行必须单独收集：<c>Skip</c> 的用例在 trx 里 outcome 是 NotExecuted，
    它既不是绿也不是红。把它算进 total 却不算失败，正是「没有保障伪装成有保障」。
    """
    root = ET.parse(path).getroot()
    counters: dict[str, str] = {}
    failed: list[str] = []
    skipped: list[str] = []
    for elem in root.iter():
        name = local(elem.tag)
        if name == "Counters" and not counters:
            counters = {local(k): v for k, v in elem.attrib.items()}
        elif name == "UnitTestResult":
            outcome = elem.attrib.get("outcome", "")
            test_name = elem.attrib.get("testName", "?")
            if outcome == "Failed":
                failed.append(test_name)
            elif outcome in ("NotExecuted", "Inconclusive", "NotRunnable"):
                skipped.append(test_name)
    return counters, failed, skipped


def has_apparatus(key: str) -> bool:
    """这一格在链测试里真的被调用了吗？

    只看调用点（`S06Segments.`），不看文件是否存在：
    文件存在但没人调，等于没有装置——那正是「写了没接上」。
    """
    if not SEGMENTS.exists():
        return False
    if not (SEGMENTS / f"{key}Segments.cs").exists():
        return False
    if not CHAIN_SOURCE.exists():
        return False
    text = CHAIN_SOURCE.read_text(encoding="utf-8")
    return re.search(rf"\b{key}Segments\.", text) is not None


def main() -> int:
    if len(sys.argv) != 2 or not re.fullmatch(r"S(0[1-9]|10)", sys.argv[1]):
        print("BLOCKED 用法：python scripts/stage_gate.py S01 … S10")
        return 2
    key = sys.argv[1]

    if not has_apparatus(key):
        print(f"{key} BLOCKED 本格没有装置：Segments/{key}Segments.cs 未在 RuntimeFlowChainTests 里被调用")
        print("   判据只在被链调用的断言上成立；文件存在但没人调等于没验。")
        return 1

    with tempfile.TemporaryDirectory(prefix="aw-stage-") as tmp:
        cmd = [
            "dotnet", "test", str(E2E_PROJECT), "--nologo",
            "--filter", CHAIN_FILTER,
            "--logger", "trx;LogFileName=stage.trx",
            "--results-directory", tmp,
        ]
        run = subprocess.run(
            cmd, cwd=ROOT, capture_output=True, text=True,
            encoding="utf-8", errors="replace",
        )
        trx = Path(tmp) / "stage.trx"
        if not trx.exists():
            print(f"{key} BLOCKED 测试未运行（dotnet test 退出码 {run.returncode}）")
            for line in (run.stdout + run.stderr).strip().splitlines()[-8:]:
                print("   " + line)
            return 1
        counters, failed, skipped = read_trx(trx)
        total = int(counters.get("total", "0"))
        failed_n = int(counters.get("failed", "0"))

    # 零条测试不能算通过：否则「这一格还没装置」会被误读成 PASS。
    if total == 0:
        print(f"{key} BLOCKED 链测试一条都没跑（0 条判据，不能算通过）")
        return 1
    if failed_n > 0:
        print(f"{key} BLOCKED 链上有红 → 本格不能进入下一格")
        for name in failed or ["（未取到用例名）"]:
            print("   - 红：" + name)
        for name in skipped:
            print("   - 未执行：" + name)
        return 1
    # 未执行 ≠ 通过：链上有步骤没有装置守着，状态必须是 BLOCKED。
    if skipped:
        print(f"{key} BLOCKED {len(skipped)} 条链判据未执行（无装置），不能进入下一格")
        for name in skipped:
            print("   - 未执行：" + name)
        return 1

    print(f"{key} PASS 由 ChainA/ChainB/ChainC 覆盖，{total}/{total} 条链判据绿")
    return 0


if __name__ == "__main__":
    sys.exit(main())
