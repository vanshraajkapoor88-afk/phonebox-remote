// Optional lightweight WebSocket relay for PhoneBox.
// Both laptop and Android phone connect OUTWARD to this server (no router port forwarding on your laptop).
// Place behind a TLS reverse proxy (Caddy/Nginx/Cloudflare/Railway/Render) so connections use wss://.

const fs = require('fs');
const path = require('path');
const http = require('http');
const crypto = require('crypto');
const { WebSocketServer } = require('ws');

// Minimal .env loader (no hardcoded secrets)
const envFile = path.join(__dirname, '.env');
if (fs.existsSync(envFile)) {
  for (const raw of fs.readFileSync(envFile, 'utf8').split(/\r?\n/)) {
    const line = raw.trim();
    if (!line || line.startsWith('#')) continue;
    const eq = line.indexOf('=');
    if (eq > 0) {
      const k = line.slice(0, eq).trim();
      const v = line.slice(eq + 1).trim().replace(/^['"]|['"]$/g, '');
      if (!process.env[k]) process.env[k] = v;
    }
  }
}

const PORT = Number(process.env.PORT || 8080);
const RELAY_TOKEN = process.env.RELAY_TOKEN || '';
if (!RELAY_TOKEN || RELAY_TOKEN === 'replace-with-a-random-32-byte-secret') {
  console.error('ERROR: Set RELAY_TOKEN in relay/.env (or environment) before starting the relay.');
  process.exit(1);
}

function safeEquals(a, b) {
  const ba = Buffer.from(String(a));
  const bb = Buffer.from(String(b));
  return ba.length === bb.length && crypto.timingSafeEqual(ba, bb);
}

// room -> { laptop: WebSocket | null, phones: Set<WebSocket> }
const rooms = new Map();

function getRoom(name) {
  let r = rooms.get(name);
  if (!r) {
    r = { laptop: null, phones: new Set() };
    rooms.set(name, r);
  }
  return r;
}

const server = http.createServer((req, res) => {
  if (req.url === '/health') {
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ ok: true, rooms: rooms.size }));
    return;
  }
  res.writeHead(404);
  res.end('Not found');
});

const wss = new WebSocketServer({ noServer: true, maxPayload: 2 * 1024 * 1024 });

server.on('upgrade', (req, socket, head) => {
  const auth = req.headers.authorization || '';
  const bearer = auth.startsWith('Bearer ') ? auth.slice(7) : '';
  if (!safeEquals(bearer, RELAY_TOKEN)) {
    socket.write('HTTP/1.1 401 Unauthorized\r\n\r\n');
    socket.destroy();
    return;
  }

  const url = new URL(req.url, `http://${req.headers.host || 'localhost'}`);
  const role = url.searchParams.get('role');
  const roomName = (url.searchParams.get('room') || 'default').slice(0, 64);
  if (role !== 'laptop' && role !== 'phone') {
    socket.write('HTTP/1.1 400 Bad Request\r\n\r\n');
    socket.destroy();
    return;
  }

  wss.handleUpgrade(req, socket, head, (ws) => {
    wss.emit('connection', ws, { role, roomName });
  });
});

wss.on('connection', (ws, { role, roomName }) => {
  const room = getRoom(roomName);
  if (role === 'laptop') {
    if (room.laptop && room.laptop.readyState === 1) room.laptop.close(4000, 'Replaced');
    room.laptop = ws;
  } else {
    room.phones.add(ws);
  }

  ws.send(JSON.stringify({ type: 'relay_ack', role, room: roomName }));

  ws.on('message', (data, isBinary) => {
    if (isBinary) return;
    const text = data.toString('utf8');
    if (role === 'phone') {
      if (room.laptop && room.laptop.readyState === 1) {
        room.laptop.send(text);
      } else {
        ws.send(JSON.stringify({ type: 'error', error: 'Laptop is offline from relay.' }));
      }
    } else {
      for (const p of room.phones) {
        if (p.readyState === 1) p.send(text);
      }
    }
  });

  ws.on('close', () => {
    if (role === 'laptop' && room.laptop === ws) room.laptop = null;
    else room.phones.delete(ws);
    if (!room.laptop && room.phones.size === 0) rooms.delete(roomName);
  });
});

server.listen(PORT, '0.0.0.0', () => {
  console.log(`PhoneBox relay listening on port ${PORT}`);
});
