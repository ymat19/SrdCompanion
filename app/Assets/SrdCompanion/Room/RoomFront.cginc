#ifndef SRDCOMPANION_ROOM_FRONT_INCLUDED
#define SRDCOMPANION_ROOM_FRONT_INCLUDED

// ELF-MN1 の箱の手前の面（世界の座標の平面。SrdViewSpaceFit が毎フレーム設定する）。ELF-MN1 に接続していない間は 0 で、何も切らない。
float4 _SrdRoomFront;

void ClipAtRoomFront(float3 world)
{
    clip(dot(_SrdRoomFront.xyz, world) + _SrdRoomFront.w);
}

#endif
