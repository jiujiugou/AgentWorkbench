#!/usr/bin/env bash
# 本地小 CI：一条命令跑完编译、后端测试、文档检查、前端判据。
#
#   ./scripts/ci.sh          # 全量：编译 → 后端全部测试 → 前端判据 → 文档三件套
#   ./scripts/ci.sh --fast   # 快查：跳过编译与后端测试，只跑文档三件套（约 15 秒）
#
# 特点：无网络、无 --restore（AI 会话里 restore 是坏的）、无 CI 服务、跑完即退。
# 判定：任一步出现「新红」就退出非零；已知红基线只告警不阻塞（见 KNOWN_REDS）。
# 错误格式：WHAT 发现了什么 / FIX 怎么改 / REF 去哪核对。
#
# 红条怎么读：**不解析 dotnet test 的控制台文字**，只读 TRX XML。
# 曾经这里靠 `grep '^ *失败 AgentWorkbench'` 抽失败名——那是中文 locale 的输出，
# 换英文 locale 就一条也抽不到，CI 于是全绿。判定不能依赖界面语言。

set -uo pipefail
cd "$(dirname "$0")/.." || exit 2

FAST=0
[[ "${1:-}" == "--fast" ]] && FAST=1

# 已知红基线：只允许这些用例红，出现名单外的红即失败。
#
# 当前为空，且**空是正确状态**：没有任何被接受的预期红。
# 2026-11-23 的 5 条基线（DocRoutingGateTests.R0/R1、SessionContractTests.F47×3）随
# dac0d1f「按职责分界」重构一并删除了测试类（见 docs/kb/contracts/memory.toml 的两条
# 「未验，不冒充通过」），名单却一直留着——那 5 条永远匹配不到，只会遮住将来的真红。
#
# 维护规则：用例修好后从名单删一行；新增基线必须写清理由。
# 名单里对不上本次真跑用例的条目会被点名（陈旧条目），不允许只增不减。
KNOWN_REDS=(
)

FAILED=0
declare -a RESULTS=()

pass() { RESULTS+=("[PASS] $1"); printf '  → PASS\n'; }
fail() { RESULTS+=("[FAIL] $1"); FAILED=1; printf '  → FAIL\n'; }

step_run() { # step_run <名称> <命令...>：退出码即判定，成功只留摘要
  local name="$1"; shift
  printf '\n── %s\n' "$name"
  local log; log="$(mktemp)"
  if "$@" >"$log" 2>&1; then
    # 成功：只打摘要行（错误数 / 引用数 / 元数据结论），不刷全过程
    grep -E '个错误|个警告|^引用 [0-9]+ 处|^全部命中|^元数据自洽|^注意：|^documents/：|^FAIL ' "$log" | sed 's/^/  /'
    pass "$name"
  else
    tail -15 "$log" | sed 's/^/  /'
    fail "$name"
    printf '  WHAT：%s 返回非零\n' "$name"
    printf '  FIX ：按上面最后 15 行定位，修到该命令自己返回 0\n'
    printf '  REF ：AGENTS.md §4 改动流程\n'
  fi
  rm -f "$log"
}

# 从 TRX 里取本次真跑到的用例名（全限定）。属性名不随 locale 变。
trx_test_names() {
  local dir="$1"
  cat "$dir"/*.trx 2>/dev/null \
    | tr '<' '\n' \
    | grep '^UnitTestResult ' \
    | sed -E 's/.*testName="([^"]*)".*/\1/' \
    | sort -u
}

step_test() {
  printf '\n── 测试（含已知红基线）\n'
  local log dir
  log="$(mktemp)"
  dir="$(mktemp -d)"
  # mktemp 在 Windows 上可能返回 `C:\Users\...` 形式；bash 的 glob 认不出反斜杠路径，
  # 于是下面 compgen / cat 静默取不到文件，报成「测试根本没跑起来」——而其实四个工程都跑完了。
  # 统一转成 POSIX 形式再交给 glob；没有 cygpath 的环境（Linux/macOS）原样返回。
  dir="$(cygpath -u "$dir" 2>/dev/null || printf '%s' "$dir")"

  # 逐工程跑，不跑解决方案级并行：
  #   - DomainSwapAc01Tests 会临时往 src/Core 写一个探针文件做「快照非恒真」自证，
  #     而 ArchitectureTests 正好在扫 src/ 源码——两边并行时门禁会扫到那个探针，
  #     表现为四条结构门禁莫名变红（单跑任一工程都是绿的）。
  #   - 四个工程还共用 %TEMP% 下的 SQLite 临时库，并行时会互相抢锁。
  # 串行的代价是几十秒，换来的是红灯可信：红就是红，不是「撞上了」。
  local project
  for project in \
    tests/AgentWorkbench.ArchitectureTests/AgentWorkbench.ArchitectureTests.csproj \
    tests/AgentWorkbench.UnitTests/AgentWorkbench.UnitTests.csproj \
    tests/AgentWorkbench.ApplicationTests/AgentWorkbench.ApplicationTests.csproj \
    tests/AgentWorkbench.EndToEndTests/AgentWorkbench.EndToEndTests.csproj; do
    dotnet test "$project" --no-restore --no-build \
      --logger trx --results-directory "$dir" >>"$log" 2>&1 || true
  done

  if ! compgen -G "$dir/*.trx" >/dev/null; then
    tail -15 "$log" | sed 's/^/  /'
    fail "测试"
    printf '  WHAT：没有产出 TRX —— 测试根本没跑起来（编译失败，或 --no-build 时产物缺失）\n'
    printf '  FIX ：先单跑 dotnet build AgentWorkbench.slnx 看编译错误\n'
    printf '  REF ：AGENTS.md §6\n'
    rm -f "$log"; rm -rf "$dir"; return 1
  fi

  # 全量用例名（用于核对基线是否陈旧，以及"到底跑了没"）
  local all; all="$(trx_test_names "$dir")"

  # 失败用例名（只认 outcome="Failed"，与界面语言无关）
  local reds
  reds="$(cat "$dir"/*.trx | tr '<' '\n' \
    | grep '^UnitTestResult ' | grep 'outcome="Failed"' \
    | sed -E 's/.*testName="([^"]*)".*/\1/' | sort -u)"

  # 计数：total / failed，逐工程累加
  local counts total failed
  counts="$(cat "$dir"/*.trx | tr '<' '\n' | grep '^Counters ' \
    | sed -E 's/.*total="([0-9]+)".*failed="([0-9]+)".*/\1 \2/')"
  if [[ -n "$counts" ]]; then
    total="$(printf '%s\n' "$counts" | awk '{s+=$1} END{print s+0}')"
    failed="$(printf '%s\n' "$counts" | awk '{s+=$2} END{print s+0}')"
    printf '  用例 %s 条，失败 %s 条\n' "$total" "$failed"
  fi

  if [[ -z "$all" ]]; then
    # 恒真的绿等于没验：跑了 0 条用例必须红。
    fail "测试"
    printf '  WHAT：本次一条用例都没跑（TRX 里没有任何 UnitTestResult）\n'
    printf '  FIX ：确认测试工程还在 slnx 里、且 --no-build 的产物是最新的\n'
    printf '  REF ：AGENTS.md §6\n'
    rm -f "$log"; rm -rf "$dir"; return 1
  fi

  # 基线里的死条目：对不上本次任何用例名（改名 / 删除 / 写错）。
  local stale=""
  if (( ${#KNOWN_REDS[@]} > 0 )); then
    local k
    for k in "${KNOWN_REDS[@]}"; do
      if ! printf '%s\n' "$all" | grep -qxF "$k"; then
        stale+="    $k"$'\n'
      fi
    done
  fi

  # 基线名单渲染成文本再用：空数组下 `${KNOWN_REDS[@]:-}` 在旧 bash + set -u 会炸，
  # 而「名单为空 + 出现红」正是最需要它别炸的那条路径。
  local known=""
  if (( ${#KNOWN_REDS[@]} > 0 )); then
    known="$(printf '%s\n' "${KNOWN_REDS[@]}")"
  fi

  local unexpected=""
  if [[ -n "$reds" ]]; then
    local t
    while IFS= read -r t; do
      [[ -z "$t" ]] && continue
      if [[ -z "$known" ]] || ! printf '%s\n' "$known" | grep -qxF "$t"; then
        unexpected+="    $t"$'\n'
      fi
    done <<< "$reds"
  fi

  if [[ -n "$unexpected" ]]; then
    fail "测试"
    printf '  WHAT：出现已知基线之外的新红：\n%s' "$unexpected"
    printf '  FIX ：修掉新红；若确实是"预期红"，把它加进 KNOWN_REDS 并写清理由\n'
    printf '  REF ：AGENTS.md §4 第 6/8 条\n'
    rm -f "$log"; rm -rf "$dir"; return 1
  fi

  if [[ -n "$stale" ]]; then
    # 不算失败：陈旧条目本身不代表代码坏了。但它会在每次运行里被点名，
    # 因为一条永远匹配不到的红名单正是「将来真红被遮住」的地方。
    fail "测试（基线陈旧）"
    printf '  WHAT：KNOWN_REDS 里有对不上本次用例的条目（已删除或改名）：\n%s' "$stale"
    printf '  FIX ：从 scripts/ci.sh 的 KNOWN_REDS 删掉这些行\n'
    printf '  REF ：AGENTS.md §4 第 11 条\n'
    rm -f "$log"; rm -rf "$dir"; return 1
  fi

  if [[ -n "$reds" ]]; then
    printf '  已知红 %s 条（不阻塞，名单见 KNOWN_REDS）\n' "$(printf '%s\n' "$reds" | wc -l | tr -d ' ')"
  fi
  pass "测试"
  rm -f "$log"; rm -rf "$dir"
}

step_web() {
  if [[ ! -d web/node_modules ]]; then
    printf '\n── 前端判据（vitest）\n'
    fail "前端判据"
    printf '  WHAT：web/node_modules 不存在，前端判据跑不了\n'
    printf '  FIX ：cd web && npm ci\n'
    printf '  REF ：AGENTS.md §6\n'
    return
  fi
  step_run "前端判据（vitest）" bash -c 'cd web && npm test'
}

step_consistency() { # 口径漂移恒 0：只报 WARN 数，不阻塞
  printf '\n── 口径漂移（WARN 需人裁决）\n'
  local log; log="$(mktemp)"
  if ! python scripts/doc_consistency_check.py >"$log" 2>&1; then
    fail "口径漂移"
    tail -5 "$log" | sed 's/^/  /'
    rm -f "$log"; return
  fi
  local n; n="$(grep -c '^WARN ' "$log" || true)"
  printf '  WARN %s 条（不阻塞；禁止拿数量当质量分）\n' "$n"
  pass "口径漂移"
  rm -f "$log"
}

step_run "编译" dotnet build AgentWorkbench.slnx --no-restore -v q

if [[ $FAST -eq 0 ]]; then
  step_test
  step_web
fi

step_run "文档元数据（kb_check）" python scripts/kb_check.py
step_run "引用漂移（check_doc_refs）" python scripts/check_doc_refs.py
step_consistency

printf '\n════ 汇总\n'
for r in "${RESULTS[@]}"; do printf '%s\n' "$r"; done
if [[ $FAILED -ne 0 ]]; then
  printf '\n结果：失败。先看上面每个 FAIL 的 WHAT/FIX/REF。\n'
  exit 1
fi
printf '\n结果：通过。\n'
