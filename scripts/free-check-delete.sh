#!/usr/bin/env bash
# 访客要求删除时，按报告链接删除一份免费体检。先列出这份体检，输入它显示的确认码后才删除；删除后不能恢复。
# 用法：在仓库目录执行 ./scripts/free-check-delete.sh，按提示粘贴链接。会删什么、不删什么，见 free-check-delete.sql 开头。
#
# 链接来自外人，只当数据读：取出其中 64 位令牌，其余丢掉。不要改成从命令行参数接收，链接后面夹带的命令会被终端执行。
set -euo pipefail

if (( $# > 0 )); then
    echo '用法：./scripts/free-check-delete.sh（不带参数）。请不要把链接写在命令里，按提示粘贴。' >&2
    exit 2
fi
cd "$(dirname "$0")/.."

# 服务器用 deploy/compose.yml，本机开发用根目录的 docker-compose.yml。
if [[ -f deploy/.env ]]; then
    compose=(docker compose -f deploy/compose.yml --env-file deploy/.env)
else
    compose=(docker compose)
fi

# $1 是令牌，$2 是确认码（可以为空），两个都只含 0-9 和 a-f。
run() {
    { printf "SET @link = '%s', @confirm = '%s';\n" "$1" "$2"; cat scripts/free-check-delete.sql; } |
        "${compose[@]}" exec -T mysql sh -c \
            'MYSQL_PWD="$MYSQL_PASSWORD" exec mysql --default-character-set=utf8mb4 --table -u "$MYSQL_USER" "$MYSQL_DATABASE"'
}

# 来信的内容可能不止一行。脚本没有读走的文字会留在终端里，脚本一结束就被当成命令执行。所以：
# - 关掉按键信号，夹在粘贴里的 Ctrl-C、Ctrl-Z 只当普通文字，打断不了脚本；只有查询清单时可以按 Ctrl-C 退出。
# - 读完链接以后、第二次提问之前，以及不管怎样结束之前，都把终端里剩下的输入收走，停顿 1 秒算收完。
# 挡不住的：粘贴的内容先经过 ssh 或 screen。单独一行的 ~. 会让 ssh 断开，后面的内容就在运营人员自己的电脑上执行；screen 会处理控制字符。
# 选中文字来复制，可能带上来信里看不见的几行，所以要求用「复制链接地址」，它只有一行。
# 在 Mac 上，粘贴的第一行超过约 1000 字节时终端会卡住，按 Ctrl-U 再回车可以退出。
terminal=''
drain() {
    rest=''
    if [[ -z $terminal ]]; then return; fi
    stty -icanon -echo min 0 time 10
    # 不要改用 read -n：它会把按键信号重新打开。
    rest=$(cat) || true
    stty "$quiet"
}
finish() {
    trap '' INT
    stty "$quiet"
    drain
    stty "$terminal"
}
if [[ -t 0 ]]; then
    terminal=$(stty -g)
    trap '' INT QUIT TSTP
    stty -isig
    quiet=$(stty -g)
    trap finish EXIT
fi

IFS= read -r -p '粘贴报告链接（在来信里右键点它，选「复制链接地址」），回车：' link || true
drain
if [[ ! "$link $rest" =~ /check/([0-9a-f]{64})([^0-9a-zA-Z]|$) ]]; then
    echo '这里面没有完整的报告链接，应包含 /check/ 和后面 64 位小写字母和数字。没有执行。' >&2
    exit 1
fi
token=${BASH_REMATCH[1]}

if [[ -n $terminal ]]; then stty isig quit undef susp undef; trap - INT; fi
listing=$(run "$token" '')
if [[ -n $terminal ]]; then trap '' INT; stty "$quiet"; fi
printf '%s\n' "$listing"
# 没有找到，或者现在还不能删：上面已经写明原因。
if [[ ! $listing =~ 确认码：([0-9a-f]{8}) ]]; then exit 1; fi
code=${BASH_REMATCH[1]}

drain
IFS= read -r -p '核对品牌、竞品、提交时间和邮箱，并存下上面列出的副本。确定删除，就输入上面的确认码；直接回车取消：' answer || true
if [[ ${answer//[[:space:]]/} != "$code" ]]; then
    echo '没有输入正确的确认码，没有删除。'
    exit 1
fi
# 按 Ctrl-C 只会停掉这里的命令，容器里的删除还会继续做完，所以这时不让它起作用，等结果显示出来。
echo '正在删除，请等结果显示出来。已经开始就停不下来，按 Ctrl-C 也不会取消。'
run "$token" "$code"
