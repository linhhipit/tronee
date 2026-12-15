#!/bin/bash
set -eu

exec 3<>/dev/tcp/127.0.0.1/8080
printf 'GET /health/live HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n' >&3
read -r protocol status _ <&3
[[ "$protocol" == HTTP/* && "$status" == 200 ]]
