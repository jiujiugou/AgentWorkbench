#!/usr/bin/env bash
# 第二体系（Odoo 18）的起机与建库。只在云服务器上跑，不在本机跑。
#
# 前置：Ubuntu 22.04 / 24.04，Docker 已装（没装的话本脚本会告诉你一条命令）。
# 用法：
#   cd /opt/odoo && sudo bash up.sh
#
# 它做四件事，做完就退出：
#   1. 检查 docker / docker compose
#   2. 建 addons 目录、拉起 db 与 odoo 容器
#   3. 等 8069 就绪
#   4. 建库并装 base + hr（无 demo 数据），然后让容器常驻
#
# 建库那一步用 --workers=0 单独跑一次：init 阶段不需要并发，
# 而 conf 里 workers=2 会让 init 变慢、也更容易撞上内存护栏。

set -uo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DB="${ODOO_DB:-awodoo}"

die() { echo "失败：$*" >&2; exit 1; }
ok()  { echo "  ✓ $*"; }

command -v docker >/dev/null 2>&1 || die "没有 docker。先装：
  curl -fsSL https://get.docker.com | sudo sh
  sudo systemctl enable --now docker"

docker compose version >/dev/null 2>&1 || die "没有 docker compose 插件（需要 v2，命令是 'docker compose' 而不是 'docker-compose'）"

cd "$HERE" || die "进不了 $HERE"
mkdir -p addons
ok "工作目录 $HERE"

echo "[1/4] 拉起容器"
docker compose up -d || die "compose up 失败，看 'docker compose logs db'"
ok "容器已启动"

echo "[2/4] 等 Odoo 监听 8069（最长 120 秒）"
for i in $(seq 1 60); do
  if curl -fsS --max-time 2 --noproxy '*' http://127.0.0.1:8069/web/health >/dev/null 2>&1 \
     || curl -fsS --max-time 2 --noproxy '*' -o /dev/null http://127.0.0.1:8069/ 2>/dev/null; then
    ok "8069 已就绪（${i}次探测）"
    break
  fi
  sleep 2
  [ "$i" = 60 ] && die "120 秒内没起来。看 'docker compose logs --tail=80 odoo'"
done

echo "[3/4] 建库 $DB 并装 base + hr（无 demo 数据）"
if docker compose exec -T db psql -U odoo -d postgres -tAc \
     "SELECT 1 FROM pg_database WHERE datname='$DB'" | grep -q 1; then
  ok "库 $DB 已存在，跳过建库"
else
  docker compose run --rm odoo \
    -d "$DB" -i base,hr --without-demo=all --stop-after-init \
    --workers=0 --max-cron-threads=0 \
    || die "建库失败。首次建库常见原因是 db 容器还没 accept connections，等 10 秒重跑本脚本"
  ok "库 $DB 已建，hr 模块已装"
fi

echo "[4/4] 让服务常驻"
docker compose up -d
ok "完成"

cat <<EOF

下一步：
  1) 打开 SSH 隧道（在你自己的电脑上，不是服务器上）：
       ssh -L 8069:127.0.0.1:8069 <user>@<this-host>
  2) 浏览器开 http://127.0.0.1:8069 ，登录 admin / admin
  3) 立刻改 admin 密码，并在「设置 → 用户」里给验收用的账号单独建一个
  4) 跑验收：python3 verify-hr.py

默认口令是 odoo_local_only / admin，只用于「只绑 127.0.0.1 」的前提。
一旦你把 8069 挂到公网，这两个口令必须先改。
EOF
