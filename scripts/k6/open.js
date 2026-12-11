// Open model: a request starts RATE times a second on schedule, whether or not earlier ones have been answered. Each
// request needs a free VU, and 1,500 are allocated up front, enough to keep sending through a 1 s stall at 1,000/s.
//
//   VUS  pre-allocated VUs, also the maximum (default 1500)
//
// See common.js for TARGET, DURATION, WARMUP and RATE.

import { buildOptions, duration, rate, work } from './common.js';

const vus = parseInt(__ENV.VUS || '1500', 10);

export const options = buildOptions({
  executor:        'constant-arrival-rate',
  rate:            rate,
  timeUnit:        '1s',
  duration:        duration,
  preAllocatedVUs: vus,
  maxVUs:          vus,
});

export default function () {
  work();
}
