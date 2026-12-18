Machine: 16 logical CPUs, provider cpu, 2 threads, model load 1525 ms, first call after load 588 ms vs 601 ms warm (3 words).

| text | sample | first audio ms | synth ms | audio s | RTF | stalls ms | wpm | F0 median Hz | F0 SD st | F0 p10-p90 st | pauses (n, mean ms, max ms) | chunk edge silence lead/trail ms |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| t1-summary | 30-kokoro-heart-seamed | 890 | 5529 | 12.11 | 0.457 | 0 | 226 | 201 | 3.80 | 8.05 | 4, 382, 460 | 66 / 90 |
| t1-summary | 31-kokoro-bella-seamed | 902 | 5959 | 12.45 | 0.479 | 0 | 220 | 196 | 3.14 | 6.37 | 5, 366, 500 | 84 / 110 |
| t1-summary | 32-kokoro-emma-seamed | 1005 | 5798 | 13.09 | 0.443 | 0 | 210 | 181 | 2.76 | 5.65 | 4, 428, 510 | 58 / 142 |
| t1-summary | 33-kokoro-nicole-seamed | 1162 | 7957 | 16.50 | 0.482 | 0 | 169 | 159 | 4.21 | 6.11 | 21, 191, 650 | 62 / 172 |
| t1-summary | 34-kokoro-heart-spoken-seamed | 693 | 3340 | 7.13 | 0.469 | 0 | 217 | 204 | 4.92 | 9.41 | 3, 350, 450 | 58 / 85 |
| t2-numbers | 30-kokoro-heart-seamed | 1295 | 4835 | 10.18 | 0.475 | 0 | 195 | 201 | 4.71 | 9.34 | 6, 400, 470 | 65 / 137 |
| t2-numbers | 31-kokoro-bella-seamed | 1706 | 6084 | 10.28 | 0.592 | 0 | 193 | 196 | 3.38 | 6.57 | 6, 440, 490 | 75 / 148 |
| t2-numbers | 32-kokoro-emma-seamed | 1525 | 5665 | 11.08 | 0.511 | 0 | 181 | 182 | 2.61 | 5.97 | 6, 418, 510 | 50 / 170 |
| t2-numbers | 33-kokoro-nicole-seamed | 1961 | 6600 | 13.05 | 0.506 | 0 | 156 | 156 | 4.63 | 7.20 | 14, 286, 560 | 62 / 200 |
| t2-numbers | 34-kokoro-heart-spoken-seamed | 1215 | 4355 | 8.73 | 0.499 | 0 | 206 | 201 | 4.52 | 8.38 | 4, 452, 460 | 60 / 146 |
| t3-chat | 30-kokoro-heart-seamed | 1198 | 4359 | 8.90 | 0.490 | 0 | 196 | 200 | 3.88 | 8.21 | 4, 452, 470 | 58 / 148 |
| t3-chat | 31-kokoro-bella-seamed | 1316 | 4526 | 8.96 | 0.505 | 0 | 195 | 197 | 3.75 | 6.28 | 4, 482, 490 | 70 / 162 |
| t3-chat | 32-kokoro-emma-seamed | 1407 | 5002 | 9.79 | 0.511 | 0 | 180 | 180 | 2.72 | 6.43 | 5, 408, 500 | 48 / 180 |
| t3-chat | 33-kokoro-nicole-seamed | 1652 | 5495 | 11.23 | 0.490 | 0 | 158 | 165 | 4.92 | 8.33 | 10, 312, 550 | 54 / 210 |
| t3-chat | 34-kokoro-heart-spoken-seamed | 683 | 4836 | 8.68 | 0.557 | 0 | 188 | 205 | 3.81 | 8.39 | 5, 394, 470 | 62 / 88 |
| t4-long | 30-kokoro-heart-seamed | 2063 | 13412 | 26.21 | 0.512 | 0 | 232 | 199 | 3.80 | 7.62 | 9, 350, 460 | 58 / 119 |
| t4-long | 31-kokoro-bella-seamed | 1838 | 12996 | 26.85 | 0.484 | 0 | 226 | 192 | 3.45 | 6.45 | 11, 339, 520 | 76 / 142 |
| t4-long | 32-kokoro-emma-seamed | 1636 | 12094 | 26.87 | 0.450 | 0 | 226 | 182 | 2.56 | 5.89 | 9, 390, 520 | 52 / 163 |
| t4-long | 33-kokoro-nicole-seamed | 2289 | 16697 | 34.20 | 0.488 | 0 | 180 | 160 | 5.05 | 7.59 | 36, 219, 650 | 55 / 218 |
| t4-long | 34-kokoro-heart-spoken-seamed | 1639 | 11517 | 25.60 | 0.450 | 0 | 234 | 199 | 3.67 | 7.84 | 11, 318, 470 | 61 / 91 |
