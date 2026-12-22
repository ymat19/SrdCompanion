#!/bin/sh
cd "$(dirname "$0")"
CHECK_SETTLE=12 CHECK_W=780 CHECK_H=1688 CHECK_TAG=fix-iphone CHECK_ACTIVITIES=stand,read_sit,snack,drink sh run3.sh measure g6 0
echo "g6 終わり $(date +%T)"
rm -f trace-fix.csv
PROTO_FOLLOW=1 PROTO_VERT=1 PROTO_BOUNDS_ZONE=0.1 PROTO_FOLLOW_DAMP=0.5 PROTO_TRACE=$PWD/trace-fix.csv CHECK_CAPTURE_FPS=20 CHECK_WARM=35 CHECK_REC=60 CHECK_W=780 CHECK_H=1688 CHECK_TAG=fix CHECK_ACTIVITIES=drink sh run3.sh follow g7 1
echo "g7 終わり $(date +%T)"
