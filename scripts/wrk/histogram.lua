-- Writes wrk's latency histogram and run summary to /out when the run ends, because --latency prints only four
-- percentiles. done() gets the same histogram wrk prints from: already back-filled for coordinated omission.
--
-- /out/wrk-histogram.csv  latency_us,count: one row per distinct latency, ascending.
-- /out/wrk-summary.json   duration_us, requests, bytes and the error counts.

function done(summary, latency, requests)
   local histogram = assert(io.open("/out/wrk-histogram.csv", "w"))
   histogram:write("latency_us,count\n")
   for i = 1, #latency do
      local value, count = latency(i)
      histogram:write(string.format("%d,%d\n", value, count))
   end
   histogram:close()

   local errors = summary.errors
   local file = assert(io.open("/out/wrk-summary.json", "w"))
   file:write(string.format(
      '{"durationUs":%d,"requests":%d,"bytes":%d,"errors":{"connect":%d,"read":%d,"write":%d,"status":%d,"timeout":%d}}\n',
      summary.duration, summary.requests, summary.bytes,
      errors.connect, errors.read, errors.write, errors.status, errors.timeout))
   file:close()
end
