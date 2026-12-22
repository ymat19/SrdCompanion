# Item 91 follow（drink）の設計の途中経過（razorbill、2026-12-22 11:20）

作業用コピー: /tmp/claude-1000/-home-ymat19-orca-workspaces-SrdCompanion-tope/3a2e697a-721f-4305-a741-d9bfc9f9e2c8/scratchpad/f（30bffb5 に下の 2 つのパッチを当てたもの）。

## 分かったこと

1. 30bffb5 の EatArm.anim が、ビルド時のアバターの範囲を 1.552 m から 2.276 m（最小 y -0.758）に広げている。顔の半径と中心が膨らみ、全部の構図で頭の上が約 90 px 空く。SceneBuilder-skip-eatarm.patch で除外すると、stand 23 px、read_sit 43 px、snack 43 px（iPhone 780x1688）に戻る。コーディネーターに報告済み（vaquita が修正）。
2. snack（座る姿勢）は read_sit と同じ倍率（10.619 と 10.618）、同じ頭の上の空き（43 px）。問題なし。
3. drink の毎フレームの倍率は、幅ではなく頭の上端で決まる（sFull と sVert が全フレームで一致。trace-fix.csv）。上端は全フレームで頭（顔の中心＋半径）で、手ではない。目標の倍率は飲む動作の約 3.5 秒周期で往復し、かがむ瞬間に大きく寄る。
4. 箱の奥行きを、いまの体の範囲から取っても（PROTO_BODYZ=1）、倍率はほぼ同じ。原因ではない。
5. 倍率を「Loop で見た最大に固定（引く向きにだけ更新）」すると、EatArm を除外したビルドで 11.732〜11.740（main の全身の構図 13.118 の 1.12 倍、立つ構図 11.167 の 0.95 倍）。60 秒で倍率の幅 0.1%、切れたフレーム 0、頭の上の空き 62〜241 px（main は 418〜463 px）。最大の 99.9% に届くのは Loop に入って 8.4 秒。
6. 横は、デッドゾーン 10〜90%、0.5 秒の SmoothDamp、ハードリミット 5%（Position Composer の Dead Zone、Damping、Hard Limits）。対象の右端が 0.98〜0.995 まで出たフレームが 60 秒で 8 回（切れてはいない。LateUpdate のあとの手の動きの 1 フレームの遅れと見ている、仮説）。

## 残り

- 右端が 0.95 を越える 8 フレームの原因の確認。
- iPad（820x1180）と ELF-MN1（CHECK_ELF=1）での drink の確認。
- 設計書 item91-framing-design.md の 6.3 を、上の結果で書き直す（tope が書いた 6.3.3 の値は EatArm の範囲が膨らんだビルドの値）。
- 試作のパッチを ~/.orca/bots/srddev/files/item91-shots/tools/ に置き、worker_done。
- 作業用コピー（上の f と tope の scratchpad）を消す。
