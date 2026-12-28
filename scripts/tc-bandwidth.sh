#!/usr/bin/env bash
# 整机带宽上限（tc）。这是「限速」在本方案里能做到的部分：
#   - Xray 内核只做流量统计，不做整形；每节点单独限速需要给每个节点独立 fwmark + tc class，
#     而当前 OutboundMark 是全局二值（0 / 0x01000000），所以先给整机一个总额度。
# 用法（root，宿主机，不要进容器里跑）：
#   bash tc-bandwidth.sh 100mbit        # 上传 100Mbit + 下载 100Mbit
#   bash tc-bandwidth.sh 100mbit 1gbit  # 上传 100Mbit，下载 1Gbit
#   bash tc-bandwidth.sh --clear        # 清空规则
#
# 说明：
#   - 上传 = 服务器发出去（客户端下载走这条，通常是最需要限的）。
#   - 下载 = 服务器收进来（客户端上传），用 ifb 做入向整形，需要 modprobe ifb。
#   - 容器跑 exitlink 时必须在宿主机执行：容器里默认没有 NET_ADMIN。
set -euo pipefail

if [[ ${EUID} -ne 0 ]]; then echo '需要 root 执行' >&2; exit 1; fi

iface=${IFACE:-$(ip -4 route show default | awk '{print $5; exit}')}
[[ -n ${iface:-} ]] || { echo '找不到默认网卡，用 IFACE=eth0 指定' >&2; exit 1; }
ifb=ifb-exitlink

clear_rules() {
    tc qdisc del dev "$iface" root 2>/dev/null || true
    tc qdisc del dev "$iface" ingress 2>/dev/null || true
    tc qdisc del dev "$ifb" root 2>/dev/null || true
    ip link set dev "$ifb" down 2>/dev/null || true
    ip link del "$ifb" 2>/dev/null || true
    echo "已清空 $iface 上的限速规则"
}

if [[ ${1:-} == --clear ]]; then clear_rules; exit 0; fi

up=${1:-100mbit}
down=${2:-}
[[ -n $up ]] || { echo '用法：tc-bandwidth.sh <上传速率> [下载速率] | --clear' >&2; exit 1; }

clear_rules

# 上传方向：HTB 根 class 直接限速（default class 就是全部流量）。
tc qdisc add dev "$iface" root handle 1: htb default 10
tc class add dev "$iface" parent 1: classid 1:10 htb rate "$up" ceil "$up" burst 256k cburst 256k
echo "网卡 $iface 上传已限制为 $up"

if [[ -n $down ]]; then
    modprobe ifb numifbs=1 2>/dev/null || true
    ip link add "$ifb" type ifb 2>/dev/null || true
    ip link set dev "$ifb" up
    tc qdisc add dev "$iface" handle ffff: ingress
    tc filter add dev "$iface" parent ffff: protocol all u32 match u32 0 0 action mirred egress redirect dev "$ifb"
    tc qdisc add dev "$ifb" root handle 2: htb default 20
    tc class add dev "$ifb" parent 2: classid 2:20 htb rate "$down" ceil "$down" burst 256k cburst 256k
    echo "网卡 $iface 下载已限制为 $down"
fi

echo '查看状态：tc -s qdisc show dev '"$iface"'；清空：bash tc-bandwidth.sh --clear'
echo '注意：这只是地址池整机的上限，按客户 / 按节点分配额度仍要靠面板里的配额封顶。'
