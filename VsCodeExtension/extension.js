const vscode = require('vscode');
const fs = require('fs');
const path = require('path');
const net = require('net');
const os = require('os');
const { execFile } = require('child_process');

const CMD_FILE = '.sica-launcher-cmd.json';
const ACK_FILE = '.sica-launcher-ack.json';
const DEFAULT_JAVA_OPTS =
  '-Xms256M -Xmx2048M -XX:MetaspaceSize=96M -XX:MaxMetaspaceSize=512m -Djava.net.preferIPv4Stack=true -Djboss.modules.system.pkgs=org.jboss.byteman';

let lastHandledId = null;

// ==================== HELPERS DE CAMINHO / CONFIG ====================

function getAppDataDir() {
  const base = process.env.APPDATA || path.join(os.homedir(), 'AppData', 'Roaming');
  return path.join(base, 'SicaLauncher');
}

function getProfilesPath() {
  return path.join(getAppDataDir(), 'db-profiles.json');
}

function loadProfiles() {
  try {
    const p = getProfilesPath();
    if (fs.existsSync(p)) {
      const data = JSON.parse(fs.readFileSync(p, 'utf8'));
      if (Array.isArray(data)) return data;
    }
  } catch {}
  return [];
}

function saveProfiles(profiles) {
  const dir = getAppDataDir();
  fs.mkdirSync(dir, { recursive: true });
  fs.writeFileSync(getProfilesPath(), JSON.stringify(profiles, null, 2), 'utf8');
}

function loadLauncherConfig() {
  try {
    const p = path.join(getAppDataDir(), 'config.json');
    if (fs.existsSync(p)) return JSON.parse(fs.readFileSync(p, 'utf8'));
  } catch {}
  return {};
}

function stripJsonComments(str) {
  // Remove comentários // fora de strings (seguro para URLs https:// dentro de aspas)
  let out = '';
  let inStr = false;
  let esc = false;
  for (let i = 0; i < str.length; i++) {
    const ch = str[i];
    if (inStr) {
      out += ch;
      if (esc) esc = false;
      else if (ch === '\\') esc = true;
      else if (ch === '"') inStr = false;
    } else {
      if (ch === '"') {
        inStr = true;
        out += ch;
      } else if (ch === '/' && str[i + 1] === '/') {
        while (i < str.length && str[i] !== '\n') i++;
        if (i < str.length) out += '\n';
      } else if (ch === '/' && str[i + 1] === '*') {
        i += 2;
        while (i < str.length && !(str[i] === '*' && str[i + 1] === '/')) i++;
        i++;
      } else {
        out += ch;
      }
    }
  }
  return out;
}

function getPrimaryWorkspaceFolder() {
  const folders = vscode.workspace.workspaceFolders || [];
  if (folders.length === 0) return null;
  // Prefere a pasta que tiver .vscode/tasks.json com SICA
  for (const f of folders) {
    const tj = path.join(f.uri.fsPath, '.vscode', 'tasks.json');
    if (fs.existsSync(tj)) return f;
  }
  return folders[0];
}

function resolveEnv() {
  const folder = getPrimaryWorkspaceFolder();
  const wsRoot = folder ? folder.uri.fsPath : '';
  const launcherCfg = loadLauncherConfig();

  let javaHome = launcherCfg.Jdk8Path || '';
  let wildFlyPath = launcherCfg.WildFlyPath || '';
  let javaOpts = DEFAULT_JAVA_OPTS;

  if (wsRoot) {
    const tasksPath = path.join(wsRoot, '.vscode', 'tasks.json');
    if (fs.existsSync(tasksPath)) {
      try {
        const parsed = JSON.parse(stripJsonComments(fs.readFileSync(tasksPath, 'utf8')));
        const env = parsed?.options?.env || {};
        if (env.JAVA_HOME) javaHome = String(env.JAVA_HOME).replace(/\$\{workspaceFolder\}/g, wsRoot);
        if (env.JBOSS_HOME) wildFlyPath = String(env.JBOSS_HOME).replace(/\$\{workspaceFolder\}/g, wsRoot);
        if (env.JAVA_OPTS) javaOpts = String(env.JAVA_OPTS);
      } catch {}
    }

    if (!wildFlyPath) {
      const localWf = path.join(wsRoot, 'wildfly-Final-1');
      if (fs.existsSync(path.join(localWf, 'bin', 'standalone.bat'))) wildFlyPath = localWf;
    }
  }

  let httpPort = 8080;
  let managementPort = 9990;
  const debugPort = 8787;
  let hasSicaDS = false;
  let currentDb = null;
  let deployState = 'Não publicado';

  if (wildFlyPath && fs.existsSync(path.join(wildFlyPath, 'standalone', 'configuration', 'standalone.xml'))) {
    const xmlPath = path.join(wildFlyPath, 'standalone', 'configuration', 'standalone.xml');
    try {
      const xml = fs.readFileSync(xmlPath, 'utf8');
      const offsetM = /port-offset="([^"]+)"/i.exec(xml);
      const offset = parsePortExpr(offsetM ? offsetM[1] : '0', 0);

      const httpM = /<socket-binding\s+name="http"\s+port="([^"]+)"/i.exec(xml);
      const mgmtM = /<socket-binding\s+name="management-http"\s+port="([^"]+)"/i.exec(xml);
      httpPort = parsePortExpr(httpM ? httpM[1] : '8080', 8080) + offset;
      managementPort = parsePortExpr(mgmtM ? mgmtM[1] : '9990', 9990) + offset;

      currentDb = parseSicaDsFromXml(xml);
      hasSicaDS = !!currentDb;
    } catch {}

    const depBase = path.join(wildFlyPath, 'standalone', 'deployments', 'SICA-ear.ear');
    if (fs.existsSync(depBase + '.deployed')) deployState = 'Publicado (.deployed)';
    else if (fs.existsSync(depBase + '.isdeploying')) deployState = 'Publicando...';
    else if (fs.existsSync(depBase + '.dodeploy')) deployState = 'Aguardando WildFly (.dodeploy)';
    else if (fs.existsSync(depBase + '.failed')) deployState = 'Falhou (.failed)';
    else if (fs.existsSync(path.join(depBase, 'SicaWeb.war'))) deployState = 'Exploded pronto';
  }

  return {
    folder,
    wsRoot,
    javaHome,
    wildFlyPath,
    javaOpts,
    httpPort,
    managementPort,
    debugPort,
    hasSicaDS,
    currentDb,
    deployState
  };
}

function parsePortExpr(expr, fallback) {
  if (!expr) return fallback;
  const m = /:(\d+)\}/.exec(expr);
  if (m) return parseInt(m[1], 10);
  const n = parseInt(String(expr).trim(), 10);
  return Number.isNaN(n) ? fallback : n;
}

// ==================== PARSER / WRITER XML SicaDS ====================

function unescapeXml(s) {
  return (s || '')
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&quot;/g, '"')
    .replace(/&apos;/g, "'")
    .replace(/&amp;/g, '&');
}

function escapeXml(s) {
  return String(s || '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

function parseJdbcUrl(url) {
  const res = { Host: '', Port: '1433', DatabaseName: '', EncryptTrustCert: false };
  const m = /^jdbc:sqlserver:\/\/([^:;/?]+)(?::(\d+))?/i.exec(url || '');
  if (m) {
    res.Host = m[1];
    res.Port = m[2] || '1433';
  }
  const parts = (url || '').split(';').slice(1);
  for (const p of parts) {
    const idx = p.indexOf('=');
    if (idx < 0) continue;
    const k = p.slice(0, idx).trim().toLowerCase();
    const v = p.slice(idx + 1).trim();
    if (k === 'databasename') res.DatabaseName = v;
    if (k === 'trustservercertificate' && v.toLowerCase() === 'true') res.EncryptTrustCert = true;
  }
  return res;
}

function matchSicaDsBlock(xml) {
  const regex = /<datasource\b[^>]*?(?:pool-name="SicaDS"|jndi-name="java:\/SicaDS")[^>]*>[\s\S]*?<\/datasource>/i;
  return regex.exec(xml);
}

function parseSicaDsFromXml(xml) {
  const m = matchSicaDsBlock(xml);
  if (!m) return null;
  const block = m[0];
  const tag = (name) => {
    const r = new RegExp(`<${name}>([\\s\\S]*?)<\\/${name}>`, 'i').exec(block);
    return r ? unescapeXml(r[1].trim()) : '';
  };

  const url = tag('connection-url');
  const parsed = parseJdbcUrl(url);
  return {
    ConnectionUrl: url,
    Host: parsed.Host,
    Port: parsed.Port,
    DatabaseName: parsed.DatabaseName,
    EncryptTrustCert: parsed.EncryptTrustCert,
    DriverName: tag('driver') || 'sqlserver',
    MinPoolSize: parseInt(tag('min-pool-size'), 10) || 10,
    MaxPoolSize: parseInt(tag('max-pool-size'), 10) || 30,
    Prefill: tag('prefill').toLowerCase() !== 'false',
    UserName: tag('user-name'),
    Password: tag('password')
  };
}

function writeSicaDsToStandaloneXml(wildFlyPath, settings) {
  const xmlPath = path.join(wildFlyPath, 'standalone', 'configuration', 'standalone.xml');
  if (!fs.existsSync(xmlPath)) {
    throw new Error('standalone.xml não encontrado em ' + xmlPath);
  }

  const backupPath = xmlPath + '.bak-pre-sicads';
  if (!fs.existsSync(backupPath)) {
    fs.copyFileSync(xmlPath, backupPath);
  }

  let xml = fs.readFileSync(xmlPath, 'utf8');
  const url = (settings.ConnectionUrl || '').trim();
  const drv = (settings.DriverName || 'sqlserver').trim();
  const minP = Number.isFinite(settings.MinPoolSize) ? settings.MinPoolSize : 10;
  const maxP = Number.isFinite(settings.MaxPoolSize) ? settings.MaxPoolSize : 30;
  const prefill = settings.Prefill === false ? 'false' : 'true';
  const user = (settings.UserName || '').trim();
  const pass = settings.Password || '';

  const newBlock =
`<datasource jta="true" jndi-name="java:/SicaDS" pool-name="SicaDS" enabled="true" use-ccm="false">
                    <connection-url>${escapeXml(url)}</connection-url>
                    <driver>${escapeXml(drv)}</driver>
                    <pool>
                        <min-pool-size>${minP}</min-pool-size>
                        <max-pool-size>${maxP}</max-pool-size>
                        <prefill>${prefill}</prefill>
                    </pool>
                    <security>
                        <user-name>${escapeXml(user)}</user-name>
                        <password>${escapeXml(pass)}</password>
                    </security>
                    <validation>
                        <check-valid-connection-sql>SELECT 1</check-valid-connection-sql>
                        <validate-on-match>true</validate-on-match>
                    </validation>
                </datasource>`;

  const existing = matchSicaDsBlock(xml);
  if (existing) {
    xml = xml.slice(0, existing.index) + newBlock + xml.slice(existing.index + existing[0].length);
  } else {
    const drvIdx = xml.search(/<drivers\b/i);
    if (drvIdx >= 0) {
      xml = xml.slice(0, drvIdx) + newBlock + '\n                ' + xml.slice(drvIdx);
    } else {
      throw new Error('Seção <datasources>/<drivers> não encontrada no standalone.xml.');
    }
  }

  fs.writeFileSync(xmlPath, xml, 'utf8');
}

// ==================== REDE & PROCESSOS ====================

function checkPortListening(port, host = '127.0.0.1', timeoutMs = 280) {
  return new Promise((resolve) => {
    const sock = new net.Socket();
    let done = false;
    const finish = (ok) => {
      if (done) return;
      done = true;
      try { sock.destroy(); } catch {}
      resolve(ok);
    };
    sock.setTimeout(timeoutMs);
    sock.once('connect', () => finish(true));
    sock.once('timeout', () => finish(false));
    sock.once('error', () => finish(false));
    sock.connect(port, host);
  });
}

function testTcpHost(host, port, timeoutMs = 4500) {
  return new Promise((resolve) => {
    const start = Date.now();
    const sock = new net.Socket();
    let done = false;
    const finish = (ok, err) => {
      if (done) return;
      done = true;
      try { sock.destroy(); } catch {}
      resolve({ ok, ms: Date.now() - start, error: err || '' });
    };
    sock.setTimeout(timeoutMs);
    sock.once('connect', () => finish(true));
    sock.once('timeout', () => finish(false, 'Tempo esgotado (verifique VPN/firewall)'));
    sock.once('error', (e) => finish(false, e.message));
    sock.connect(port, host);
  });
}

function runJbossCli(envInfo, cliCommand) {
  return new Promise((resolve) => {
    const cli = path.join(envInfo.wildFlyPath, 'bin', 'jboss-cli.bat');
    const env = {
      ...process.env,
      JAVA_HOME: envInfo.javaHome,
      JBOSS_HOME: envInfo.wildFlyPath,
      NOPAUSE: 'true',
      JAVA_OPTS: envInfo.javaOpts
    };
    execFile(
      'cmd.exe',
      ['/d', '/c', `"${cli}" --connect --controller=localhost:${envInfo.managementPort} --command=${cliCommand}`],
      { cwd: path.join(envInfo.wildFlyPath, 'bin'), env, windowsHide: true, timeout: 45000 },
      (err, stdout, stderr) => {
        resolve({ ok: !err, stdout: stdout || '', stderr: stderr || '' });
      }
    );
  });
}

function delay(ms) {
  return new Promise((r) => setTimeout(r, ms));
}

function startWildFlyInTerminal(envInfo, termName = 'WildFly 18 (SICA)') {
  if (!envInfo.wildFlyPath) {
    vscode.window.showErrorMessage('WildFly não configurado neste workspace.');
    return;
  }

  // Fecha terminal anterior do WildFly se existir
  for (const t of vscode.window.terminals) {
    if (t.name === termName) {
      try { t.dispose(); } catch {}
    }
  }

  const binDir = path.join(envInfo.wildFlyPath, 'bin');
  const standaloneBat = path.join(binDir, 'standalone.bat');
  const terminal = vscode.window.createTerminal({
    name: termName,
    shellPath: 'cmd.exe',
    cwd: binDir,
    env: {
      JAVA_HOME: envInfo.javaHome,
      JBOSS_HOME: envInfo.wildFlyPath,
      NOPAUSE: 'true',
      JAVA_OPTS: envInfo.javaOpts
    }
  });

  terminal.show(false);
  terminal.sendText(`"${standaloneBat}" --debug ${envInfo.debugPort}`, true);
}

async function stopWildFlyGracefully(envInfo) {
  const isUp = await checkPortListening(envInfo.managementPort);
  if (!isUp) return true;

  await runJbossCli(envInfo, ':shutdown');
  for (let i = 0; i < 35; i++) {
    await delay(1000);
    const mgmtUp = await checkPortListening(envInfo.managementPort);
    const dbgUp = await checkPortListening(envInfo.debugPort);
    if (!mgmtUp && !dbgUp) {
      await delay(500);
      return true;
    }
  }
  return false;
}

async function runWorkspaceTaskByLabel(label) {
  const tasks = await vscode.tasks.fetchTasks();
  const found = tasks.find((t) => t.name === label);
  if (!found) {
    vscode.window.showWarningMessage(`Task "${label}" não encontrada em .vscode/tasks.json.`);
    return false;
  }
  await vscode.tasks.executeTask(found);
  return true;
}

// ==================== PONTE LEGADA DO SicaLauncher.exe ====================

function processLauncherCommandFile(vscDir) {
  const cmdPath = path.join(vscDir, CMD_FILE);
  if (!fs.existsSync(cmdPath)) return;

  let data;
  try {
    data = JSON.parse(fs.readFileSync(cmdPath, 'utf8'));
  } catch {
    return;
  }

  if (!data || !data.id || data.id === lastHandledId) return;
  if (data.createdAtUtc && Date.now() - data.createdAtUtc > 60000) {
    try { fs.unlinkSync(cmdPath); } catch {}
    return;
  }

  lastHandledId = data.id;
  try { fs.unlinkSync(cmdPath); } catch {}

  if (data.action === 'start-wildfly') {
    const termName = data.terminalName || 'WildFly 18 (SICA)';
    for (const t of vscode.window.terminals) {
      if (t.name === termName) {
        try { t.dispose(); } catch {}
      }
    }

    const terminal = vscode.window.createTerminal({
      name: termName,
      shellPath: 'cmd.exe',
      cwd: data.binDir || undefined,
      env: data.env || undefined
    });

    terminal.show(false);
    terminal.sendText(data.command, true);

    try {
      fs.writeFileSync(
        path.join(vscDir, ACK_FILE),
        JSON.stringify({ id: data.id, ok: true, time: Date.now() }),
        'utf8'
      );
    } catch {}
  }
}

// ==================== WEBVIEW SIDEBAR PROVIDER ====================

class SicaPanelProvider {
  constructor(context, onStateUpdated) {
    this.context = context;
    this.view = null;
    this.onStateUpdated = onStateUpdated;
  }

  resolveWebviewView(webviewView) {
    this.view = webviewView;
    webviewView.webview.options = { enableScripts: true };

    const htmlPath = path.join(this.context.extensionPath, 'webview.html');
    webviewView.webview.html = fs.readFileSync(htmlPath, 'utf8');

    webviewView.webview.onDidReceiveMessage((msg) => this.handleMessage(msg));
    webviewView.onDidChangeVisibility(() => {
      if (webviewView.visible) this.pushState();
    });
  }

  post(message) {
    if (this.view) {
      try { this.view.webview.postMessage(message); } catch {}
    }
  }

  async pushState() {
    const env = resolveEnv();
    const [wildFlyRunning, debugListening] = await Promise.all([
      checkPortListening(env.managementPort),
      checkPortListening(env.debugPort)
    ]);
    const profiles = loadProfiles();

    const state = {
      type: 'state',
      wsRoot: env.wsRoot,
      wildFlyPath: env.wildFlyPath,
      httpPort: env.httpPort,
      managementPort: env.managementPort,
      debugPort: env.debugPort,
      hasSicaDS: env.hasSicaDS,
      currentDb: env.currentDb,
      deployState: env.deployState,
      wildFlyRunning,
      debugListening,
      profiles
    };

    this.post(state);
    if (this.onStateUpdated) this.onStateUpdated(state);
    return state;
  }

  async switchAndRestart(settings, profileName, restartWildFly) {
    const env = resolveEnv();
    if (!env.wildFlyPath) {
      this.post({ type: 'toast', kind: 'err', text: 'WildFly não encontrado neste workspace.' });
      return;
    }

    const label = profileName ? `${profileName} (${settings.DatabaseName || 'SicaDS'})` : (settings.DatabaseName || 'SicaDS');

    await vscode.window.withProgress(
      { location: vscode.ProgressLocation.Notification, title: `SICA: Aplicando banco ${label}...`, cancellable: false },
      async (progress) => {
        try {
          const isRunning = await checkPortListening(env.managementPort);
          if (isRunning) {
            progress.report({ message: 'Parando WildFly...' });
            this.post({ type: 'toast', kind: 'info', text: 'Parando WildFly para trocar o banco...' });
            const stopped = await stopWildFlyGracefully(env);
            if (!stopped) {
              this.post({ type: 'toast', kind: 'err', text: 'Não foi possível parar o WildFly.' });
              vscode.window.showErrorMessage('Não foi possível parar o WildFly antes de trocar o banco.');
              return;
            }
          }

          progress.report({ message: 'Gravando SicaDS no standalone.xml...' });
          writeSicaDsToStandaloneXml(env.wildFlyPath, settings);

          if (restartWildFly) {
            progress.report({ message: 'Subindo WildFly no terminal integrado...' });
            startWildFlyInTerminal(env);
            this.post({ type: 'toast', kind: 'ok', text: `Banco trocado para ${label}! WildFly subindo no terminal do VS Code.` });
            vscode.window.showInformationMessage(`SICA: Banco alterado para ${label} e WildFly reiniciado no terminal!`);
          } else {
            this.post({ type: 'toast', kind: 'ok', text: `SicaDS (${label}) gravado no standalone.xml!` });
          }
        } catch (err) {
          this.post({ type: 'toast', kind: 'err', text: 'Erro ao gravar SicaDS: ' + err.message });
          vscode.window.showErrorMessage('Erro ao gravar SicaDS: ' + err.message);
        }
      }
    );

    await this.pushState();
  }

  async handleMessage(msg) {
    const env = resolveEnv();

    switch (msg.type) {
      case 'ready':
      case 'refresh':
        await this.pushState();
        break;

      case 'loadCurrentDb': {
        if (env.currentDb) {
          const profiles = loadProfiles();
          const match = profiles.find(
            (p) => (p.Settings?.ConnectionUrl || '').toLowerCase() === (env.currentDb.ConnectionUrl || '').toLowerCase()
          );
          this.post({
            type: 'populateDb',
            settings: env.currentDb,
            profileName: match ? match.Name : (env.currentDb.DatabaseName || '')
          });
        } else {
          this.post({ type: 'toast', kind: 'err', text: 'SicaDS não encontrado no standalone.xml.' });
        }
        break;
      }

      case 'saveProfile': {
        const list = loadProfiles();
        const idx = list.findIndex((p) => (p.Name || '').toLowerCase() === msg.name.toLowerCase());
        const item = { Name: msg.name, Settings: msg.settings };
        if (idx >= 0) list[idx] = item;
        else list.push(item);
        saveProfiles(list);
        this.post({ type: 'toast', kind: 'ok', text: `Perfil "${msg.name}" salvo localmente!` });
        await this.pushState();
        break;
      }

      case 'deleteProfile': {
        const list = loadProfiles().filter((p) => (p.Name || '').toLowerCase() !== msg.name.toLowerCase());
        saveProfiles(list);
        this.post({ type: 'toast', kind: 'info', text: `Perfil "${msg.name}" removido.` });
        await this.pushState();
        break;
      }

      case 'switchProfile': {
        const prof = loadProfiles().find((p) => p.Name === msg.name);
        if (!prof) {
          this.post({ type: 'toast', kind: 'err', text: 'Perfil não encontrado.' });
          return;
        }
        await this.switchAndRestart(prof.Settings, prof.Name, true);
        break;
      }

      case 'applyDb': {
        await this.switchAndRestart(msg.settings, msg.profileName, !!msg.restartWildFly);
        break;
      }

      case 'testTcp': {
        if (!msg.host) {
          this.post({ type: 'toast', kind: 'err', text: 'Informe o Host/IP para testar.' });
          return;
        }
        this.post({ type: 'toast', kind: 'info', text: `Testando ${msg.host}:${msg.port}...` });
        const res = await testTcpHost(msg.host, msg.port);
        if (res.ok) {
          this.post({ type: 'toast', kind: 'ok', text: `✔ Porta ${msg.host}:${msg.port} acessível (${res.ms} ms)!` });
        } else {
          this.post({ type: 'toast', kind: 'err', text: `✖ Falha em ${msg.host}:${msg.port}: ${res.error}` });
        }
        break;
      }

      case 'startWildFlyDebug': {
        if (!env.folder) return;
        const ok = await vscode.debug.startDebugging(env.folder, 'WildFly: iniciar + debug (8787)');
        if (!ok) startWildFlyInTerminal(env);
        break;
      }

      case 'attachDebugAutoSync': {
        if (!env.folder) return;
        await vscode.debug.startDebugging(env.folder, 'WildFly: anexar debug + auto-sync');
        break;
      }

      case 'startWildFlyOnly': {
        startWildFlyInTerminal(env);
        this.post({ type: 'toast', kind: 'info', text: 'WildFly iniciando no terminal integrado...' });
        break;
      }

      case 'stopWildFly': {
        this.post({ type: 'toast', kind: 'info', text: 'Parando WildFly...' });
        const stopped = await stopWildFlyGracefully(env);
        this.post({
          type: 'toast',
          kind: stopped ? 'ok' : 'err',
          text: stopped ? 'WildFly parado com sucesso.' : 'Não foi possível confirmar a parada do WildFly.'
        });
        await this.pushState();
        break;
      }

      case 'testSicaDS': {
        const up = await checkPortListening(env.managementPort);
        if (!up) {
          this.post({ type: 'toast', kind: 'err', text: 'Inicie o WildFly primeiro para testar o SicaDS.' });
          return;
        }
        this.post({ type: 'toast', kind: 'info', text: 'Testando pool java:/SicaDS...' });
        const res = await runJbossCli(env, '/subsystem=datasources/data-source=SicaDS:test-connection-in-pool');
        const ok = res.ok && res.stdout.includes('"success"');
        this.post({
          type: 'toast',
          kind: ok ? 'ok' : 'err',
          text: ok ? '✔ SicaDS conectado com sucesso!' : '✖ Falha no teste SicaDS (verifique VPN/credenciais).'
        });
        break;
      }

      case 'tailLog': {
        await runWorkspaceTaskByLabel('WildFly: acompanhar server.log');
        break;
      }

      case 'cleanServer': {
        const up = await checkPortListening(env.managementPort);
        if (up) {
          this.post({ type: 'toast', kind: 'err', text: 'Pare o WildFly antes de limpar o servidor.' });
          return;
        }
        const ans = await vscode.window.showWarningMessage(
          'Apagar deployments, log, tmp, timer-service-data e wsdl do WildFly? (standalone.xml e módulos são mantidos)',
          { modal: true },
          'Sim, limpar'
        );
        if (ans !== 'Sim, limpar') return;

        const script = path.join(env.wsRoot, '.vscode', 'scripts', 'wildfly-limpar.ps1');
        if (fs.existsSync(script)) {
          const term = vscode.window.createTerminal({ name: 'WildFly: Limpar' });
          term.show(false);
          term.sendText(
            `powershell.exe -NoProfile -ExecutionPolicy Bypass -File "${script}" -JbossHome "${env.wildFlyPath}" -Confirmacao Sim`,
            true
          );
        } else {
          await runWorkspaceTaskByLabel('WildFly: limpar servidor');
        }
        break;
      }

      case 'runTask': {
        await runWorkspaceTaskByLabel(msg.label);
        break;
      }

      case 'openBrowser': {
        vscode.env.openExternal(vscode.Uri.parse(`http://localhost:${env.httpPort}/`));
        break;
      }
    }
  }
}

// ==================== ACTIVATE ====================

function activate(context) {
  // Status Bar: Banco ativo + Status do WildFly
  const sbServer = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Left, 50);
  sbServer.command = 'sicaPanel.openPanel';
  sbServer.tooltip = 'Abrir Painel SICA na barra lateral';

  const sbDb = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Left, 49);
  sbDb.command = 'sicaPanel.switchDatabase';
  sbDb.tooltip = 'Clique para trocar o perfil de banco SicaDS (para e reinicia o WildFly)';

  const updateStatusBar = (st) => {
    if (!st.wildFlyPath) {
      sbServer.hide();
      sbDb.hide();
      return;
    }
    sbServer.text = st.wildFlyRunning ? `$(pulse) SICA :${st.httpPort}` : '$(debug-stop) SICA: Parado';
    sbServer.backgroundColor = undefined;
    sbServer.show();

    const dbName = st.currentDb?.DatabaseName || (st.hasSicaDS ? 'SicaDS' : 'Sem banco');
    sbDb.text = `$(database) ${dbName}`;
    sbDb.show();
  };

  const provider = new SicaPanelProvider(context, updateStatusBar);

  context.subscriptions.push(
    sbServer,
    sbDb,
    vscode.window.registerWebviewViewProvider('sicaPanel.mainView', provider, {
      webviewOptions: { retainContextWhenHidden: true }
    }),
    vscode.commands.registerCommand('sicaPanel.openPanel', () => {
      vscode.commands.executeCommand('workbench.view.extension.sica-panel-container');
    }),
    vscode.commands.registerCommand('sicaPanel.startWildFlyDebug', async () => {
      const env = resolveEnv();
      if (env.folder) await vscode.debug.startDebugging(env.folder, 'WildFly: iniciar + debug (8787)');
    }),
    vscode.commands.registerCommand('sicaPanel.stopWildFly', async () => {
      const env = resolveEnv();
      await stopWildFlyGracefully(env);
      provider.pushState();
    }),
    vscode.commands.registerCommand('sicaPanel.switchDatabase', async () => {
      const env = resolveEnv();
      const profiles = loadProfiles();
      if (profiles.length === 0) {
        vscode.commands.executeCommand('workbench.view.extension.sica-panel-container');
        vscode.window.showInformationMessage('Nenhum perfil salvo ainda — abra o Painel SICA > Banco de Dados > ⚙ Configurar para criar seus perfis.');
        return;
      }

      const items = profiles.map((p) => {
        const isCurrent =
          env.currentDb &&
          (p.Settings?.ConnectionUrl || '').toLowerCase() === (env.currentDb.ConnectionUrl || '').toLowerCase();
        return {
          label: (isCurrent ? '$(check) ' : '$(database) ') + p.Name,
          description: p.Settings?.DatabaseName || '',
          detail: p.Settings?.ConnectionUrl || '',
          profile: p
        };
      });
      items.push({ label: '$(gear) Abrir Painel SICA para editar/criar perfis...', description: '', detail: '', profile: null });

      const picked = await vscode.window.showQuickPick(items, {
        placeHolder: 'Selecione o perfil de banco SicaDS (para o WildFly, grava standalone.xml e sobe novamente)'
      });
      if (!picked) return;
      if (!picked.profile) {
        vscode.commands.executeCommand('workbench.view.extension.sica-panel-container');
        return;
      }
      await provider.switchAndRestart(picked.profile.Settings, picked.profile.Name, true);
    })
  );

  // Atualiza status ao vivo a cada 4 segundos
  provider.pushState();
  const pollTimer = setInterval(() => provider.pushState(), 4000);
  context.subscriptions.push({ dispose: () => clearInterval(pollTimer) });

  // Mantém a ponte de comandos do SicaLauncher.exe
  const folders = vscode.workspace.workspaceFolders || [];
  for (const folder of folders) {
    const vscDir = path.join(folder.uri.fsPath, '.vscode');
    setTimeout(() => processLauncherCommandFile(vscDir), 400);

    const pattern = new vscode.RelativePattern(folder, '.vscode/' + CMD_FILE);
    const watcher = vscode.workspace.createFileSystemWatcher(pattern);
    const handler = () => setTimeout(() => processLauncherCommandFile(vscDir), 120);
    watcher.onDidCreate(handler);
    watcher.onDidChange(handler);
    context.subscriptions.push(watcher);

    const cmdTimer = setInterval(() => processLauncherCommandFile(vscDir), 1000);
    context.subscriptions.push({ dispose: () => clearInterval(cmdTimer) });
  }
}

function deactivate() {}

module.exports = { activate, deactivate };
