// Open model with too few VUs: the same as open.js, but at most 100 VUs. During a 1 s stall at 1,000/s about 1,000
// requests are due; once all 100 VUs are waiting, k6 skips the rest and counts them in dropped_iterations instead of
// sending them.
//
//   VUS  pre-allocated VUs, also the maximum (default 100)
//
// See common.js for TARGET, DURATION, WARMUP and RATE.

import { buildOptions, duration, rate, work } from './common.js';

const vus = parseInt(__ENV.VUS || '100', 10);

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
