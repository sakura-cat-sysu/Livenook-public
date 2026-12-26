#!/bin/bash
# Both callers set cache and a private stage directory. Verify even on a cache hit.
fetch_macos_file() {
    local name=$1 digest=$2 url=$3 file="$cache/$1"
    if [[ ! -f "$file" ]]; then
        if [[ "${LIVENOOK_OFFLINE:-0}" == 1 ]]; then
            echo "离线缓存缺少 ${name}，请联网构建一次。" >&2
            exit 1
        fi
        echo "下载 $name"
        curl -q --fail --silent --show-error --location --proto '=https' --proto-redir '=https' \
            --connect-timeout 20 --max-time 300 --retry 2 --output "$stage/download" "$url"
        file="$stage/download"
    fi
    local actual
    actual=$(shasum -a 256 < "$file")
    if [[ "${actual%% *}" != "$digest" ]]; then
        echo "$name SHA-256 不匹配，构建已停止。请检查来源和 $cache 中的文件。" >&2
        exit 1
    fi
    if [[ "$file" == "$stage/download" ]]; then mv "$file" "$cache/$name"; fi
}
