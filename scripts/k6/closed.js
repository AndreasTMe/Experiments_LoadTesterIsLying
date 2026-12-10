// Closed model: 50 VUs, each sending a request, waiting for the response, then sleeping THINK_MS before the next.
// With about 0.7 ms per request and 50 ms of think time, each VU sends about 20 requests/s, about 1,000/s in all, but
// only while responses come back: when the service stalls, every VU waits and nothing more is sent.
//
//   VUS       virtual users (default 50)
//   THINK_MS  sleep after each response, in ms (default 50)
//
// See common.js for TARGET, DURATION, WARMUP and RATE.

import { sleep } from 'k6';
import { buildOptions, duration, work } from './common.js';

const vus     = parseInt(__ENV.VUS || '50', 10);
const thinkMs = parseFloat(__ENV.THINK_MS || '50');

export const options = buildOptions({
  executor: 'constant-vus',
  vus:      vus,
  duration: duration,
});

export default function () {
  work();
  sleep(thinkMs / 1000);
}
