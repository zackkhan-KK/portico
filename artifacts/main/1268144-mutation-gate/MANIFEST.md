# Merge 1268144 (mutation gate): supervisor reproduction

The supervisor ran the committed gate (sha256 3ea0ac39adfe3b2d2dd2a497dafee59ea0b1b5222e90a4d205f7ff7fcd096282) on a fresh postgres:16.

- Control: GREEN in all 8 parallel copies.
- Result: 50 mutants, 17 killed, 22 survived, 11 inert, 0 infra; exit 1.
- survivors.txt and inert.txt are identical to the committed baseline artifacts/mutation/20261126T225242Z-f64f7e8/.

The files here are copied from that reproduction run.
