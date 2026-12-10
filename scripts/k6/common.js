// Settings and the request shared by the k6 scripts. Every setting can be changed with -e NAME=value.
//
//   TARGET    the URL to load (default http://service:8080/work)
//   DURATION  the measured part of the run (default 5m)
//   WARMUP    a warm-up before it, left out of the measured numbers; 0s turns it off (default 10s)
//   RATE      requests/s for the open scripts (default 1000)
//
// Each script runs a "warmup" scenario and then a "measured" one. The summary's numbers tagged {scenario:measured}
// are the run's result; the untagged totals include the warm-up. The raw output (--out json=...) has every sample with
// its scenario tag.

import http from 'k6/http';

export const target   = __ENV.TARGET || 'http://service:8080/work';
export const duration = __ENV.DURATION || '5m';
export const warmup   = __ENV.WARMUP || '10s';
export const rate     = parseInt(__ENV.RATE || '1000', 10);

export function work() {
  http.get(target, { tags: { name: 'work' } });
}

// Builds the options: the warm-up (unless WARMUP is 0s) followed by the measured scenario. The warm-up is the measured
// scenario, shorter and stopped without a grace period, so the two never overlap and k6 hands the warm-up's VUs, with
// their open connections, to the measured scenario instead of starting new ones. The arrival-rate executors take VUs
// in turn, so a warm-up with at least as many requests as VUs (10 s at 1,000/s for 1,500 VUs) opens every VU's
// connection before the measured part; a stall then never needs new connections.
export function buildOptions(measured) {
  const scenarios = {};
  const warm      = warmup !== '0s' && warmup !== '0';

  if (warm) {
    scenarios.warmup = Object.assign({}, measured, { duration: warmup, gracefulStop: '0s' });
  }

  scenarios.measured = Object.assign({}, measured, { startTime: warm ? warmup : '0s' });

  return {
    scenarios:             scenarios,
    discardResponseBodies: true,
    summaryTrendStats:     ['avg', 'min', 'med', 'max', 'p(90)', 'p(95)', 'p(99)', 'p(99.9)', 'p(99.99)', 'count'],
    // Thresholds that always pass, so the summary shows these metrics for the measured scenario on their own.
    thresholds: {
      'http_req_duration{scenario:measured}':   ['max>=0'],
      'http_req_blocked{scenario:measured}':    ['max>=0'],
      'http_req_connecting{scenario:measured}': ['max>=0'],
      'iteration_duration{scenario:measured}':  ['max>=0'],
      'http_reqs{scenario:measured}':           ['count>=0'],
      'http_req_failed{scenario:measured}':     ['rate>=0'],
      'dropped_iterations{scenario:measured}':  ['count>=0'],
    },
  };
}
