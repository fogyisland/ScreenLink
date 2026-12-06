// 模拟安卓端：按 docs/PROTOCOL.md 实现的 TCP 服务端，用于验证 Windows 端。
// 用法: node mock-android.js [port]
const net = require('net');
const fs = require('fs');
const path = require('path');

const PORT = parseInt(process.argv[2] || '5099', 10);
const OUT = path.join(__dirname, 'received.h264');

const T = {
  HELLO: 0x01, STREAM_CONFIG: 0x02, VIDEO_FRAME: 0x03, VIDEO_PARAMS: 0x04, PING: 0x05, BYE: 0x06,
  READY: 0x11, INPUT: 0x12, PONG: 0x13, STATS: 0x14, HELLO_ACK: 0x15,
};

let frameCount = 0, byteCount = 0, auCount = 0, auList = [];
const chunks = [];

const server = net.createServer((sock) => {
  console.log('[mock] 客户端已连接', sock.remoteAddress + ':' + sock.remotePort);

  let buf = Buffer.alloc(0);
  sock.on('data', (d) => {
    buf = Buffer.concat([buf, d]);
    while (buf.length >= 5) {
      const type = buf[0];
      const len = buf.readUInt32LE(1);
      if (buf.length < 5 + len) break;
      const payload = buf.subarray(5, 5 + len);
      buf = buf.subarray(5 + len);
      handle(type, payload);
    }
  });
  sock.on('close', () => console.log('[mock] 连接断开'));
  sock.on('error', (e) => console.log('[mock] 错误', e.message));

  function send(type, payload) {
    const h = Buffer.alloc(5);
    h[0] = type;
    h.writeUInt32LE(payload.length, 1);
    sock.write(Buffer.concat([h, payload]));
  }

  function handle(type, payload) {
    switch (type) {
      case T.HELLO: {
        const ver = payload.readUInt32LE(0), flags = payload.readUInt32LE(4);
        console.log(`[mock] Hello version=${ver} flags=0x${flags.toString(16)}`);
        const ack = Buffer.alloc(4); ack.writeUInt32LE(1, 0);
        send(T.HELLO_ACK, ack);
        const ready = Buffer.alloc(4); ready.writeUInt32LE(1, 0);
        send(T.READY, ready);
        break;
      }
      case T.STREAM_CONFIG: {
        const w = payload.readUInt32LE(0), h = payload.readUInt32LE(4), fps = payload.readUInt32LE(8);
        const kind = payload[12];
        const ox = payload.readInt32LE(13), oy = payload.readInt32LE(17);
        const rw = payload.readUInt32LE(21), rh = payload.readUInt32LE(25);
        const titleLen = payload.readUInt16LE(29);
        const title = payload.subarray(31, 31 + titleLen).toString('utf8');
        console.log(`[mock] StreamConfig ${w}x${h}@${fps} kind=${kind} origin=(${ox},${oy}) region=${rw}x${rh} title="${title}"`);
        break;
      }
      case T.VIDEO_PARAMS: {
        const br = payload.readUInt32LE(0), fps = payload.readUInt32LE(4), gop = payload.readUInt32LE(8);
        console.log(`[mock] VideoParams bitrate=${br} fps=${fps} gop=${gop}s`);
        break;
      }
      case T.VIDEO_FRAME: {
        frameCount++; byteCount += payload.length;
        chunks.push(Buffer.from(payload));
        // 按 AUD(9) 切分访问单元
        auList.push(Buffer.from(payload));
        if (frameCount % 30 === 0) {
          console.log(`[mock] 已收 ${frameCount} 帧, ${byteCount} 字节`);
          fs.writeFileSync(OUT, Buffer.concat(chunks));
        }
        break;
      }
      case T.PING: {
        send(T.PONG, payload);
        break;
      }
      case T.BYE:
        console.log('[mock] 收到 Bye');
        break;
    }
  }

  // 每秒发一次 Stats
  const statsTimer = setInterval(() => {
    const s = Buffer.alloc(8);
    s.writeUInt32LE(30, 0);
    s.writeFloatLE(4.5, 4);
    try { send(T.STATS, s); } catch {}
  }, 1000);
  sock.on('close', () => clearInterval(statsTimer));
});

server.listen(PORT, '127.0.0.1', () => {
  console.log(`[mock] 模拟安卓端已监听 127.0.0.1:${PORT}`);
});

process.on('SIGINT', () => {
  fs.writeFileSync(OUT, Buffer.concat(chunks));
  console.log(`[mock] 已保存 ${chunks.length} 帧到 ${OUT}`);
  process.exit(0);
});
