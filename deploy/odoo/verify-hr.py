#!/usr/bin/env python3
"""第二业务体系（Odoo 18 hr 模块）的三条验收：这三条决定 OdooHrActionSet 要写多少。

为什么是这三条，而不是「装完就算接入」：

  1. 父子成环必须被**它**拒绝 —— 拒绝码来自对方引擎（_check_parent_id），
     不是我们写的 if。这是「接入必须接对方的业务流程」的落点。
  2. 改 manager 必须**级联**改下属的 parent_id —— 一次写产生多个副作用，
     是前像/逆动作设计里最容易漏的形态。
  3. 越权必须被**它**拒绝 —— 权限判定来自对方（group_hr_user），
     我们只拿 allow/deny。

只用标准库，服务器上装了 python3 就能跑。

用法：
    python3 verify-hr.py --db awodoo --login admin --password admin

    # 第 3 条需要另建一个「非 HR 用户」才测得出；不给就跳过并说明原因：
    python3 verify-hr.py --login2 hrviewer --password2 '...'

    # 保留造出来的数据，方便进界面核对：
    python3 verify-hr.py --keep
"""

from __future__ import annotations

import argparse
import json
import urllib.error
import urllib.request
import uuid


class RpcError(Exception):
    """Odoo 侧抛出的异常。name 是它的异常类名，message 是它自己的措辞。"""

    def __init__(self, name: str, message: str):
        super().__init__(f"{name}: {message}")
        self.name = name
        self.message = message


def rpc(url: str, service: str, method: str, args: list, timeout: int = 120):
    payload = {
        "jsonrpc": "2.0",
        "method": "call",
        "id": 1,
        "params": {"service": service, "method": method, "args": args},
    }
    req = urllib.request.Request(
        url.rstrip("/") + "/jsonrpc",
        data=json.dumps(payload).encode("utf-8"),
        headers={"Content-Type": "application/json"},
    )
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            body = json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as exc:
        raw = exc.read().decode("utf-8", "replace")
        try:
            body = json.loads(raw)
        except ValueError:
            raise RpcError("HttpError", f"HTTP {exc.code}: {raw[:200]}") from None

    if "error" in body:
        err = body["error"] or {}
        data = err.get("data") or {}
        # ValidationError / AccessError 的真实类型与措辞都在 data 里；
        # 只有 data 缺失（协议级错误）时才退回外层 message。
        raise RpcError(
            data.get("name") or err.get("message") or "RpcError",
            data.get("message") or err.get("message") or "",
        )
    return body.get("result")


class Session:
    def __init__(self, url: str, db: str, login: str, password: str):
        self.url, self.db, self.login, self.password = url, db, login, password
        uid = rpc(url, "common", "authenticate", [db, login, password, {}])
        if not uid:
            raise RpcError("AuthenticationFailed", f"login={login} db={db} 认证失败")
        self.uid = uid

    def x(self, model: str, method: str, *args, timeout: int = 120):
        return rpc(
            self.url, "object", "execute_kw",
            [self.db, self.uid, self.password, model, method, list(args)],
            timeout=timeout,
        )


class Report:
    def __init__(self):
        self.items: list[tuple[str, bool, str]] = []

    def add(self, name: str, passed: bool, detail: str):
        self.items.append((name, passed, detail))
        print(f"  [{'通过' if passed else '失败'}] {name}")
        for line in (detail or "").splitlines():
            print(f"         {line}")

    def skipped(self, name: str, why: str):
        self.items.append((name, True, "跳过"))
        print(f"  [跳过] {name}\n         {why}")

    def summary(self) -> int:
        failed = [i for i in self.items if not i[1]]
        print("\n" + "=" * 62)
        print(f"共 {len(self.items)} 条，通过 {len(self.items) - len(failed)}，失败 {len(failed)}")
        for name, _, detail in failed:
            print(f"  x {name}：{(detail or '').splitlines()[0] if detail else ''}")
        return len(failed)


def ensure_hr(s: Session):
    ids = s.x("ir.module.module", "search", [["name", "=", "hr"]])
    if not ids:
        raise RpcError("ModuleNotFound", "ir.module.module 里没有 hr，这套不是标准社区版？")
    state = s.x("ir.module.module", "read", ids, ["state"])[0]["state"]
    if state == "installed":
        print("  hr 模块：已安装")
        return
    print(f"  hr 模块：{state}，正在安装（可能要一两分钟）…")
    s.x("ir.module.module", "button_immediate_install", ids, timeout=900)
    print("  hr 模块：已安装")


def check_recursive_department(s: Session, tag: str, made: dict) -> tuple[bool, str]:
    dept = s.x("hr.department", "create", {"name": f"VERIFY-ROOT-{tag}"})
    made.setdefault("department", []).append(dept)
    try:
        s.x("hr.department", "write", [dept], {"parent_id": dept})
    except RpcError as exc:
        # 实测（Odoo 18.0-20261203）：自己指向自己时，先挡下来的是 ORM 的
        # _parent_store 环检测，抛 UserError/Recursion Detected，
        # 比 hr 自己那条 @api.constrains('parent_id') 更早。
        # 源码里有两种拒绝码，走哪一条取决于环的形状，所以这里两者都认，
        # 但要把实际命中的那个记下来——适配器要翻译的就是它。
        if ("Recursion" in exc.message or "recursive" in exc.message.lower()):
            return True, f"对方拒绝码：{exc.name}\n对方措辞：{exc.message}"
        return False, f"报错了但不是环检测：{exc.name} / {exc.message}"
    return False, (
        "成环被静默接受了。说明 hr 没装对，或 Odoo 版本行为变了 —— "
        "上去看 addons/hr/models/hr_department.py 与 ORM 的 _parent_store"
    )


def check_manager_cascade(s: Session, tag: str, made: dict) -> tuple[bool, str]:
    m1 = s.x("hr.employee", "create", {"name": f"VERIFY-M1-{tag}"})
    m2 = s.x("hr.employee", "create", {"name": f"VERIFY-M2-{tag}"})
    made.setdefault("employee", []).extend([m1, m2])

    dept = s.x("hr.department", "create", {"name": f"VERIFY-DEPT-{tag}", "manager_id": m1})
    made.setdefault("department", []).append(dept)

    emp = s.x("hr.employee", "create",
              {"name": f"VERIFY-E-{tag}", "department_id": dept, "parent_id": m1})
    made.setdefault("employee", []).append(emp)

    before = s.x("hr.employee", "read", [emp], ["parent_id"])[0]["parent_id"]
    if not (isinstance(before, list) and before and before[0] == m1):
        return False, f"前置条件不成立：员工初始上级不是 M1，而是 {before}"

    s.x("hr.department", "write", [dept], {"manager_id": m2})
    after = s.x("hr.employee", "read", [emp], ["parent_id"])[0]["parent_id"]

    if isinstance(after, list) and after and after[0] == m2:
        return True, (
            f"一次 write(manager_id) 产生了级联副作用：员工 {emp} 的上级 "
            f"{before[1]} -> {after[1]}。\n"
            "这是前像/逆动作必须处理的形态：写一个字段，改了别人的字段。"
        )
    return False, f"没有级联：期望上级变成 M2({m2})，实际仍是 {after}"


def check_permission(s2: Session, made: dict) -> tuple[bool, str]:
    try:
        dept = s2.x("hr.department", "create", {"name": "VERIFY-SHOULD-NOT-EXIST"})
    except RpcError as exc:
        if "AccessError" in exc.name or "Access Rights" in exc.message:
            return True, f"对方拒绝码：{exc.name}\n对方措辞：{exc.message}"
        return False, f"被拒了但不是权限原因：{exc.name} / {exc.message}"
    made.setdefault("department", []).append(dept)
    return False, "只读用户创建部门成功了 —— 这个账号其实有 HR 权限，第 3 条没测到"


def xmlid_id(s: Session, module: str, name: str) -> int:
    rec = s.x("ir.model.data", "search_read",
              [["module", "=", module], ["name", "=", name]], ["res_id"])
    if not rec:
        raise RpcError("XmlIdNotFound", f"{module}.{name} 不存在")
    return rec[0]["res_id"]


def ensure_low_priv_user(s: Session, login: str, password: str, made: dict) -> None:
    """造一个「只有 base.group_user」的账号，用来真正测越权。

    为什么必须显式给分组：实测在 Odoo 18 上，只给 name/login/password 建出来的用户
    会自带 hr.group_hr_user（建部门直接成功），于是「越权测试」测的是自己的默认值，
    不是权限判定。字段名是 groups_id（不是 17 之后有人以为的 group_ids）。
    """
    gid = xmlid_id(s, "base", "group_user")
    ids = s.x("res.users", "search", [["login", "=", login]])
    if ids:
        s.x("res.users", "write", ids, {"password": password, "groups_id": [(6, 0, [gid])]})
        return
    uid = s.x("res.users", "create", {
        "name": "VERIFY ReadOnly",
        "login": login,
        "password": password,
        "groups_id": [(6, 0, [gid])],
    })
    made.setdefault("user", []).append(uid)


def cleanup(s: Session, made: dict):
    for emp in made.get("employee", []):
        try:
            s.x("hr.employee", "unlink", [emp])
        except RpcError:
            pass
    for dept in made.get("department", []):
        try:
            s.x("hr.department", "unlink", [dept])
        except RpcError:
            pass
    for uid in made.get("user", []):
        try:
            s.x("res.users", "unlink", [uid])
        except RpcError:
            pass


def main() -> int:
    ap = argparse.ArgumentParser(description="Odoo 18 hr 模块三条验收")
    ap.add_argument("--url", default="http://127.0.0.1:8069")
    ap.add_argument("--db", default="awodoo")
    ap.add_argument("--login", default="admin")
    ap.add_argument("--password", default="admin")
    ap.add_argument("--login2", help="第 3 条用的低权限账号")
    ap.add_argument("--password2")
    ap.add_argument(
        "--auto-user2",
        action="store_true",
        help="自动造一个低权限账号（hrviewer@example.com / VerifyOnly123）来测第 3 条，用完删掉",
    )
    ap.add_argument("--keep", action="store_true", help="不清理造出来的测试数据")
    a = ap.parse_args()

    tag = uuid.uuid4().hex[:6]
    report = Report()
    made: dict = {}

    print(f"连接 {a.url} / db={a.db} / login={a.login}")
    try:
        s = Session(a.url, a.db, a.login, a.password)
    except RpcError as exc:
        print(f"连不上或认证失败：{exc}")
        return 2
    print(f"  uid = {s.uid}")

    try:
        ensure_hr(s)

        print("\n[1] 父子成环：必须被对方拒绝")
        report.add("成环被拒", *check_recursive_department(s, tag, made))

        print("\n[2] 改 manager：必须级联改下属上级")
        report.add("manager 级联", *check_manager_cascade(s, tag, made))

        print("\n[3] 越权写：必须被对方拒绝")
        login2, password2 = a.login2, a.password2
        if a.auto_user2 and not login2:
            login2, password2 = "hrviewer@example.com", "VerifyOnly123"
            ensure_low_priv_user(s, login2, password2, made)
            print(f"  已造低权限账号 {login2}（只有 base.group_user）")

        if login2 and password2:
            try:
                s2 = Session(a.url, a.db, login2, password2)
            except RpcError as exc:
                report.add("越权被拒", False, f"login2 认证失败：{exc}")
            else:
                report.add("越权被拒", *check_permission(s2, made))
        else:
            report.skipped(
                "越权被拒",
                "没给 --login2/--password2。这一条必须用一个只有 base.group_user 的账号才测得出，"
                "用 admin 测等于什么都没测。",
            )
    finally:
        if a.keep:
            print("\n--keep：保留测试数据，进界面搜 VERIFY- 能看到")
        else:
            cleanup(s, made)

    return report.summary()


if __name__ == "__main__":
    raise SystemExit(main())
