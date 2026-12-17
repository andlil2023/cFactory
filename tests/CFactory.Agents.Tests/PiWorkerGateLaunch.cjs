// Windows: hold the actual Node process until the host assigns its job.
// Node forwards execArgv to test-file children already inside that job.
if (process.env.CFACTORY_PI_GATE_RELEASED !== '1') {
    const token = Buffer.alloc(1);
    if (require('node:fs').readSync(0, token, 0, 1, null) !== 1 || token[0] !== 0x31) process.exit(125);
    process.env.CFACTORY_PI_GATE_RELEASED = '1';
}
