const vscode = require('vscode');
const fs = require('fs');
const path = require('path');
const net = require('net');
const os = require('os');
const { exec } = require('child_process');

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
  for (const f of folders) {
    if (fs.existsSync(path.join(f.uri.fsPath, '.vscode', 'tasks.json'))) return f;
  }
  return folders[0];
}

function resolveEnv() {
  const folder = getPrimaryWorkspaceFolder();
  const wsRoot = folder ? folder.uri.fsPath : '';
  const launcherCfg = loadLauncherConfig();

  let javaHome = launcherCfg.Jdk8Path || '';
  let mavenPath = launcherCfg.MavenPath || '';
  let wildFlyPath = launcherCfg.WildFlyPath || '';
  let javaOpts = DEFAULT_JAVA_OPTS;
  let sicaWebDir = '';
  let taskLabels = [];

  if (wsRoot) {
    // Detecta pasta raiz dos módulos Maven (contém SICA-web\src\main\webapp ou SICA-ear\pom.xml).
    // IMPORTANTE: no Windows o filesystem é case-insensitive, então checar 'sica-web\pom.xml' antes
    // casava por engano com o submódulo 'SICA-web\pom.xml'!
    if (
      fs.existsSync(path.join(wsRoot, 'SICA-web', 'src', 'main', 'webapp')) ||
      fs.existsSync(path.join(wsRoot, 'SICA-ear', 'pom.xml'))
    ) {
      sicaWebDir = wsRoot;
    } else if (
      fs.existsSync(path.join(wsRoot, 'sica-web', 'SICA-web', 'src', 'main', 'webapp')) ||
      fs.existsSync(path.join(wsRoot, 'sica-web', 'SICA-ear', 'pom.xml'))
    ) {
      sicaWebDir = path.join(wsRoot, 'sica-web');
    } else if (fs.existsSync(path.join(wsRoot, 'pom.xml'))) {
      sicaWebDir = wsRoot;
    }

    // Lê settings.json para maven.executable.path se existir
    const settingsPath = path.join(wsRoot, '.vscode', 'settings.json');
    if (fs.existsSync(settingsPath)) {
      try {
        const sJson = JSON.parse(stripJsonComments(fs.readFileSync(settingsPath, 'utf8')));
        if (sJson['maven.executable.path']) {
          const mvnCmd = String(sJson['maven.executable.path']);
          if (fs.existsSync(mvnCmd)) mavenPath = path.dirname(path.dirname(mvnCmd));
        }
      } catch {}
    }

    const tasksPath = path.join(wsRoot, '.vscode', 'tasks.json');
    if (fs.existsSync(tasksPath)) {
      try {
        const parsed = JSON.parse(stripJsonComments(fs.readFileSync(tasksPath, 'utf8')));
        const env = parsed?.options?.env || {};
        if (env.JAVA_HOME) javaHome = String(env.JAVA_HOME).replace(/\$\{workspaceFolder\}/g, wsRoot);
        if (env.JBOSS_HOME) wildFlyPath = String(env.JBOSS_HOME).replace(/\$\{workspaceFolder\}/g, wsRoot);
        if (env.JAVA_OPTS) javaOpts = String(env.JAVA_OPTS);
        if (Array.isArray(parsed?.tasks)) {
          taskLabels = parsed.tasks.map((t) => t.label).filter(Boolean);
        }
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
  let deployKind = 'none';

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
    if (fs.existsSync(depBase + '.deployed')) {
      deployState = 'Publicado (.deployed)';
      deployKind = 'ok';
    } else if (fs.existsSync(depBase + '.isdeploying')) {
      deployState = 'Publicando...';
      deployKind = 'warn';
    } else if (fs.existsSync(depBase + '.dodeploy')) {
      deployState = 'Aguardando WildFly (.dodeploy)';
      deployKind = 'warn';
    } else if (fs.existsSync(depBase + '.failed')) {
      deployState = 'Deploy falhou (.failed)';
      deployKind = 'err';
    } else if (fs.existsSync(path.join(depBase, 'SicaWeb.war'))) {
      deployState = 'Exploded pronto';
      deployKind = 'none';
    }
  }

  return {
    folder,
    wsRoot,
    sicaWebDir,
    javaHome,
    mavenPath,
    wildFlyPath,
    javaOpts,
    httpPort,
    managementPort,
    debugPort,
    hasSicaDS,
    currentDb,
    deployState,
    deployKind,
    taskLabels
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

// Leitura PASSIVA da tabela TCP do Windows (ZERO conexão TCP contra porta JDWP 8787 -> elimina "handshake failed - connection prematurally closed"!)
function getTcpPortsSnapshot() {
  return new Promise((resolve) => {
    exec('netstat -ano', { windowsHide: true, timeout: 4000, maxBuffer: 2 * 1024 * 1024 }, (err, stdout) => {
      const listening = new Set();
      const establishedLocal = new Set();
      if (!err && stdout) {
        const lines = stdout.split(/\r?\n/);
        for (const line of lines) {
          const m = /^\s*TCP\s+\S+:(\d+)\s+\S+\s+(\S+)\s+\d+/i.exec(line);
          if (!m) continue;
          const port = parseInt(m[1], 10);
          const state = m[2].toUpperCase();
          if (state === 'LISTENING' || state === 'ESCUTANDO') listening.add(port);
          else if (state === 'ESTABLISHED' || state === 'ESTABELECIDA') establishedLocal.add(port);
        }
      }
      resolve({ listening, establishedLocal });
    });
  });
}

async function checkPortListening(port) {
  const snap = await getTcpPortsSnapshot();
  return snap.listening.has(port);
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

// CORRIGIDO: executa jboss-cli.bat direto no binDir via exec(shell: cmd.exe), evitando problemas de aspas do execFile no Windows
function runJbossCli(envInfo, cliCommand) {
  return new Promise((resolve) => {
    const binDir = path.join(envInfo.wildFlyPath, 'bin');
    const cli = path.join(binDir, 'jboss-cli.bat');
    if (!fs.existsSync(cli)) {
      resolve({ ok: false, stdout: '', stderr: 'jboss-cli.bat não encontrado: ' + cli });
      return;
    }
    const env = {
      ...process.env,
      JBOSS_HOME: envInfo.wildFlyPath,
      NOPAUSE: 'true',
      JAVA_OPTS: envInfo.javaOpts
    };
    if (envInfo.javaHome) env.JAVA_HOME = envInfo.javaHome;
    const fullCmd = `jboss-cli.bat --connect --controller=localhost:${envInfo.managementPort} --command=${cliCommand}`;
    exec(
      fullCmd,
      { cwd: binDir, env, shell: 'cmd.exe', windowsHide: true, timeout: 45000 },
      (err, stdout, stderr) => {
        resolve({ ok: !err, stdout: stdout || '', stderr: stderr || '' });
      }
    );
  });
}

function killWildFlyByPorts(ports) {
  return new Promise((resolve) => {
    const list = ports.join(',');
    const ps = `powershell.exe -NoProfile -Command "$pids = Get-NetTCPConnection -State Listen -LocalPort ${list} -ErrorAction SilentlyContinue | Select-Object -ExpandProperty OwningProcess -Unique; foreach($p in $pids){ Stop-Process -Id $p -Force -ErrorAction SilentlyContinue }"`;
    exec(ps, { windowsHide: true, timeout: 15000 }, () => resolve());
  });
}

function delay(ms) {
  return new Promise((r) => setTimeout(r, ms));
}

function getOrCreateTerminal(name, options) {
  for (const t of vscode.window.terminals) {
    if (t.name === name) {
      try { t.dispose(); } catch {}
    }
  }
  return vscode.window.createTerminal({ name, ...options });
}

function findExistingTerminal(name) {
  return vscode.window.terminals.find((t) => t.name === name) || null;
}

function startWildFlyInTerminal(envInfo, termName = 'WildFly 18 (SICA)') {
  if (!envInfo.wildFlyPath) {
    vscode.window.showErrorMessage('WildFly não configurado neste workspace.');
    return;
  }

  const binDir = path.join(envInfo.wildFlyPath, 'bin');
  const standaloneBat = path.join(binDir, 'standalone.bat');
  const termEnv = {
    JBOSS_HOME: envInfo.wildFlyPath,
    NOPAUSE: 'true',
    JAVA_OPTS: envInfo.javaOpts
  };
  if (envInfo.javaHome) termEnv.JAVA_HOME = envInfo.javaHome;

  const terminal = getOrCreateTerminal(termName, {
    shellPath: 'cmd.exe',
    cwd: binDir,
    env: termEnv
  });

  terminal.show(false);
  terminal.sendText(`"${standaloneBat}" --debug ${envInfo.debugPort}`, true);
}

async function stopWildFlyGracefully(envInfo) {
  const snap0 = await getTcpPortsSnapshot();
  const mgmtUp = snap0.listening.has(envInfo.managementPort);
  const httpUp = snap0.listening.has(envInfo.httpPort);
  if (!mgmtUp && !httpUp) return true;

  if (mgmtUp) {
    await runJbossCli(envInfo, ':shutdown');
    for (let i = 0; i < 20; i++) {
      await delay(1000);
      const s = await getTcpPortsSnapshot();
      const m = s.listening.has(envInfo.managementPort);
      const h = s.listening.has(envInfo.httpPort);
      const d = s.listening.has(envInfo.debugPort);
      if (!m && !h && !d) {
        await delay(400);
        return true;
      }
    }
  }

  // Fallback seguro: encerra apenas o PID das portas deste WildFly
  await killWildFlyByPorts([envInfo.managementPort, envInfo.httpPort]);
  await delay(1500);
  const sFinal = await getTcpPortsSnapshot();
  const stillUp = sFinal.listening.has(envInfo.managementPort) || sFinal.listening.has(envInfo.httpPort);
  return !stillUp;
}

// Executa task nativa via comando oficial do VS Code (suporta dependsOn, background, inputs!) com fallback
async function runTaskReliable(envInfo, label, fallbackTerminalFn) {
  if (envInfo.taskLabels.includes(label)) {
    try {
      await vscode.commands.executeCommand('workbench.action.tasks.runTask', label);
      return true;
    } catch {}
  }
  if (fallbackTerminalFn) {
    fallbackTerminalFn();
    return true;
  }
  vscode.window.showWarningMessage(`Task "${label}" não encontrada em .vscode/tasks.json.`);
  return false;
}

// ==================== AÇÕES JAVA / MAVEN (ALT+F5 & CLEAN WORKSPACE) ====================

async function updateMavenProject(envInfo, postToast) {
  if (!envInfo.wsRoot) {
    vscode.window.showWarningMessage('Abra a pasta do projeto SICA primeiro.');
    return;
  }

  const rootPom = envInfo.sicaWebDir
    ? path.join(envInfo.sicaWebDir, 'pom.xml')
    : path.join(envInfo.wsRoot, 'pom.xml');

  await vscode.window.withProgress(
    { location: vscode.ProgressLocation.Notification, title: 'SICA: Atualizando projeto Maven (Reload Projects)...', cancellable: false },
    async () => {
      try {
        if (fs.existsSync(rootPom)) {
          await vscode.commands.executeCommand('java.projectConfiguration.update', vscode.Uri.file(rootPom));
        } else {
          await vscode.commands.executeCommand('java.projectConfiguration.update');
        }
        try {
          await vscode.commands.executeCommand('maven.explorer.refresh');
        } catch {}
        postToast('ok', 'Projeto Maven atualizado (Java: Reload Projects)!');
      } catch (err) {
        postToast('err', 'Falha ao atualizar projeto: ' + err.message);
        vscode.window.showErrorMessage('Falha ao atualizar projeto Maven: ' + err.message);
      }
    }
  );
}

async function cleanJavaWorkspace(postToast) {
  try {
    postToast('info', 'Abrindo Java: Clean Java Language Server Workspace...');
    await vscode.commands.executeCommand('java.clean.workspace');
  } catch (err) {
    postToast('err', 'Extensão redhat.java não está ativa: ' + err.message);
    vscode.window.showErrorMessage('Não foi possível executar Clean Java Workspace: ' + err.message);
  }
}

async function recompileEcjDirect(postToast) {
  await vscode.window.withProgress(
    { location: vscode.ProgressLocation.Notification, title: 'SICA: Recompilando workspace no VS Code (ECJ)...', cancellable: false },
    async () => {
      try {
        const status = await vscode.commands.executeCommand('java.workspace.compile', true);
        postToast('ok', `Compilação ECJ completa concluída (status ${status ?? 'OK'})!`);
      } catch (err) {
        postToast('err', 'Falha na compilação ECJ: ' + err.message);
        vscode.window.showErrorMessage('Erro ao recompilar no VS Code (ECJ): ' + err.message);
      }
    }
  );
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
    const terminal = getOrCreateTerminal(termName, {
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

// ==================== AUTO-SYNC NATIVO AO SALVAR (XHTML / WEB / CLASSES) ====================

function formatNowTime() {
  const d = new Date();
  const p = (n) => String(n).padStart(2, '0');
  return `${p(d.getHours())}:${p(d.getMinutes())}:${p(d.getSeconds())}`;
}

function isPathInside(filePath, dirPath) {
  if (!filePath || !dirPath) return false;
  const resolvedFile = path.resolve(filePath);
  const resolvedDir = path.resolve(dirPath);
  const a = process.platform === 'win32' ? resolvedFile.toLowerCase() : resolvedFile;
  const b = process.platform === 'win32' ? resolvedDir.toLowerCase() : resolvedDir;
  const rel = path.relative(b, a);
  return !!rel && !rel.startsWith('..') && !path.isAbsolute(rel);
}

function getRelativePreservingCase(dirPath, filePath) {
  const resolvedFile = path.resolve(filePath);
  const resolvedDir = path.resolve(dirPath);
  const dirPrefix = resolvedDir.endsWith(path.sep) ? resolvedDir : resolvedDir + path.sep;
  if (
    process.platform === 'win32'
      ? resolvedFile.toLowerCase().startsWith(dirPrefix.toLowerCase())
      : resolvedFile.startsWith(dirPrefix)
  ) {
    return resolvedFile.slice(dirPrefix.length);
  }
  return path.relative(resolvedDir, resolvedFile);
}

function copyFileWithRetry(src, dest, attempts = 6) {
  fs.mkdirSync(path.dirname(dest), { recursive: true });
  let lastErr = null;
  for (let i = 0; i < attempts; i++) {
    try {
      fs.copyFileSync(src, dest);
      return true;
    } catch (e) {
      lastErr = e;
    }
  }
  throw lastErr;
}

function getExplodedTargets(envInfo) {
  if (!envInfo.wildFlyPath || !envInfo.sicaWebDir) return null;
  const app = path.join(envInfo.wildFlyPath, 'standalone', 'deployments', 'SICA-ear.ear');
  const war = path.join(app, 'SicaWeb.war');
  const ejb = path.join(app, 'SicaServer.jar');
  if (!fs.existsSync(war) || !fs.statSync(war).isDirectory()) return null;

  return {
    app,
    war,
    ejb,
    libDir: path.join(app, 'lib'),
    webappSrc: path.join(envInfo.sicaWebDir, 'SICA-web', 'src', 'main', 'webapp'),
    webResSrc: path.join(envInfo.sicaWebDir, 'SICA-web', 'src', 'main', 'resources'),
    ejbResSrc: path.join(envInfo.sicaWebDir, 'SICA-ejb', 'src', 'main', 'resources'),
    webClassesSrc: path.join(envInfo.sicaWebDir, 'SICA-web', 'target', 'classes'),
    ejbClassesSrc: path.join(envInfo.sicaWebDir, 'SICA-ejb', 'target', 'classes'),
    commonsClassesSrc: path.join(envInfo.sicaWebDir, 'SICA-commons', 'target', 'classes')
  };
}

function syncSingleSourceFile(filePath, envInfo) {
  const t = getExplodedTargets(envInfo);
  if (!t || !fs.existsSync(filePath)) return null;

  // 1) SICA-web/src/main/webapp -> SicaWeb.war/ (xhtml, js, css, html, imagens...)
  if (isPathInside(filePath, t.webappSrc)) {
    const rel = getRelativePreservingCase(t.webappSrc, filePath);
    if (path.basename(rel).toLowerCase() === 'web.xml') return null; // preserva FACELETS_REFRESH_PERIOD no deploy
    copyFileWithRetry(filePath, path.join(t.war, rel));
    return rel;
  }

  // 2) SICA-web/src/main/resources -> SicaWeb.war/WEB-INF/classes/
  if (isPathInside(filePath, t.webResSrc)) {
    const rel = getRelativePreservingCase(t.webResSrc, filePath);
    copyFileWithRetry(filePath, path.join(t.war, 'WEB-INF', 'classes', rel));
    return rel;
  }

  // 3) SICA-ejb/src/main/resources -> SicaServer.jar/
  if (isPathInside(filePath, t.ejbResSrc) && fs.existsSync(t.ejb)) {
    const rel = getRelativePreservingCase(t.ejbResSrc, filePath);
    copyFileWithRetry(filePath, path.join(t.ejb, rel));
    return rel;
  }

  return null;
}

function syncSingleClassFile(filePath, envInfo) {
  const t = getExplodedTargets(envInfo);
  if (!t || !fs.existsSync(filePath)) return { copied: false, isNew: false, isCommons: false, shortName: '' };

  const shortName = path.basename(filePath, '.class');

  if (isPathInside(filePath, t.commonsClassesSrc)) {
    // SICA-commons fica dentro de lib/SICA-commons-*.jar -> exige Redeploy Rápido para remontar o JAR!
    return { copied: false, isNew: false, isCommons: true, shortName };
  }
  if (isPathInside(filePath, t.webClassesSrc)) {
    const rel = getRelativePreservingCase(t.webClassesSrc, filePath);
    const dest = path.join(t.war, 'WEB-INF', 'classes', rel);
    const isNew = !fs.existsSync(dest);
    copyFileWithRetry(filePath, dest);
    return { copied: true, isNew, isCommons: false, shortName };
  }
  if (isPathInside(filePath, t.ejbClassesSrc) && fs.existsSync(t.ejb)) {
    const rel = getRelativePreservingCase(t.ejbClassesSrc, filePath);
    const dest = path.join(t.ejb, rel);
    const isNew = !fs.existsSync(dest);
    copyFileWithRetry(filePath, dest);
    return { copied: true, isNew, isCommons: false, shortName };
  }
  return { copied: false, isNew: false, isCommons: false, shortName: '' };
}

function getLatestMtimeMs(dirPath) {
  let maxMs = 0;
  if (!dirPath || !fs.existsSync(dirPath)) return 0;
  const stack = [dirPath];
  while (stack.length > 0) {
    const cur = stack.pop();
    let entries;
    try { entries = fs.readdirSync(cur, { withFileTypes: true }); } catch { continue; }
    for (const e of entries) {
      const full = path.join(cur, e.name);
      if (e.isDirectory()) stack.push(full);
      else {
        try {
          const ms = fs.statSync(full).mtimeMs;
          if (ms > maxMs) maxMs = ms;
        } catch {}
      }
    }
  }
  return maxMs;
}

function isCommonsJarOutdated(envInfo) {
  const t = getExplodedTargets(envInfo);
  if (!t || !fs.existsSync(t.libDir) || !fs.existsSync(t.commonsClassesSrc)) return false;
  try {
    const jarName = fs.readdirSync(t.libDir).find((n) => /^SICA-commons-\d.*\.jar$/i.test(n));
    if (!jarName) return false;
    const jarMtime = fs.statSync(path.join(t.libDir, jarName)).mtimeMs;
    const latestClass = getLatestMtimeMs(t.commonsClassesSrc);
    return latestClass > jarMtime + 1500;
  } catch {
    return false;
  }
}

function syncCommonsBeforeStart(envInfo) {
  return new Promise((resolve) => {
    const script = path.join(envInfo.wsRoot, '.vscode', 'scripts', 'sica-deploy.ps1');
    if (!fs.existsSync(script) || !envInfo.wildFlyPath || !envInfo.sicaWebDir) {
      resolve(false);
      return;
    }
    const depDir = path.join(envInfo.wildFlyPath, 'standalone', 'deployments');
    const cmd = `powershell.exe -NoProfile -ExecutionPolicy Bypass -File "${script}" -Modo Redeploy -SemAguardar -SicaWebDir "${envInfo.sicaWebDir}" -Deployments "${depDir}"`;
    exec(cmd, { cwd: envInfo.wsRoot, windowsHide: true, timeout: 60000 }, (err) => {
      resolve(!err);
    });
  });
}

// ==================== WEBVIEW SIDEBAR PROVIDER ====================

class SicaPanelProvider {
  constructor(context, onStateUpdated) {
    this.context = context;
    this.view = null;
    this.onStateUpdated = onStateUpdated;
    this.autoSyncEnabled = true;
    this.lastSyncInfo = '';
    this.needsRedeployReason = '';
    this.lastRedeployPromptAt = 0;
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

  postToast(kind, text) {
    this.post({ type: 'toast', kind, text });
  }

  async pushState() {
    const env = resolveEnv();
    const snap = await getTcpPortsSnapshot();
    const mgmtRunning = snap.listening.has(env.managementPort);
    const httpRunning = snap.listening.has(env.httpPort);
    const debugListening = snap.listening.has(env.debugPort);
    const debugAttached = snap.establishedLocal.has(env.debugPort);
    const wildFlyRunning = mgmtRunning || httpRunning;
    const profiles = loadProfiles();

    const commonsOutdated = isCommonsJarOutdated(env);
    const redeployReason = this.needsRedeployReason || (commonsOutdated ? 'SICA-commons.jar desatualizado' : '');

    const state = {
      type: 'state',
      version: '2.4',
      wsRoot: env.wsRoot,
      sicaWebDir: env.sicaWebDir,
      wildFlyPath: env.wildFlyPath,
      httpPort: env.httpPort,
      managementPort: env.managementPort,
      debugPort: env.debugPort,
      hasSicaDS: env.hasSicaDS,
      currentDb: env.currentDb,
      deployState: env.deployState,
      deployKind: env.deployKind,
      wildFlyRunning,
      debugListening,
      debugAttached,
      autoSyncEnabled: this.autoSyncEnabled,
      syncReady: !!getExplodedTargets(env),
      lastSyncInfo: this.lastSyncInfo,
      needsRedeployReason: redeployReason,
      profiles
    };

    this.post(state);
    if (this.onStateUpdated) this.onStateUpdated(state);
    return state;
  }

  async switchAndRestart(settings, profileName, restartWildFly) {
    const env = resolveEnv();
    if (!env.wildFlyPath) {
      this.postToast('err', 'WildFly não encontrado neste workspace.');
      return;
    }

    const label = profileName ? `${profileName} (${settings.DatabaseName || 'SicaDS'})` : (settings.DatabaseName || 'SicaDS');

    await vscode.window.withProgress(
      { location: vscode.ProgressLocation.Notification, title: `SICA: Aplicando banco ${label}...`, cancellable: false },
      async (progress) => {
        try {
          const isRunning = (await checkPortListening(env.managementPort)) || (await checkPortListening(env.httpPort));
          if (isRunning) {
            progress.report({ message: 'Parando WildFly...' });
            this.postToast('info', 'Parando WildFly para trocar o banco...');
            const stopped = await stopWildFlyGracefully(env);
            if (!stopped) {
              this.postToast('err', 'Não foi possível parar o WildFly.');
              vscode.window.showErrorMessage('Não foi possível parar o WildFly antes de trocar o banco.');
              return;
            }
          }

          progress.report({ message: 'Gravando SicaDS no standalone.xml...' });
          writeSicaDsToStandaloneXml(env.wildFlyPath, settings);

          if (restartWildFly) {
            progress.report({ message: 'Subindo WildFly no terminal integrado...' });
            startWildFlyInTerminal(env);
            this.postToast('ok', `Banco trocado para ${label}! WildFly subindo com debug 8787.`);
            vscode.window.showInformationMessage(`SICA: Banco alterado para ${label} e WildFly reiniciado no terminal!`);
          } else {
            this.postToast('ok', `SicaDS (${label}) gravado no standalone.xml!`);
          }
        } catch (err) {
          this.postToast('err', 'Erro ao gravar SicaDS: ' + err.message);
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
          this.postToast('err', 'SicaDS não encontrado no standalone.xml.');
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
        this.postToast('ok', `Perfil "${msg.name}" salvo localmente!`);
        await this.pushState();
        break;
      }

      case 'deleteProfile': {
        const list = loadProfiles().filter((p) => (p.Name || '').toLowerCase() !== msg.name.toLowerCase());
        saveProfiles(list);
        this.postToast('info', `Perfil "${msg.name}" removido.`);
        await this.pushState();
        break;
      }

      case 'switchProfile': {
        const prof = loadProfiles().find((p) => p.Name === msg.name);
        if (!prof) {
          this.postToast('err', 'Perfil não encontrado.');
          return;
        }
        await this.switchAndRestart(prof.Settings, prof.Name, true);
        break;
      }

      case 'applyDb':
        await this.switchAndRestart(msg.settings, msg.profileName, !!msg.restartWildFly);
        break;

      case 'testTcp': {
        if (!msg.host) {
          this.postToast('err', 'Informe o Host/IP para testar.');
          return;
        }
        this.postToast('info', `Testando ${msg.host}:${msg.port}...`);
        const res = await testTcpHost(msg.host, msg.port);
        this.postToast(
          res.ok ? 'ok' : 'err',
          res.ok ? `Porta ${msg.host}:${msg.port} acessível (${res.ms} ms)!` : `Falha em ${msg.host}:${msg.port}: ${res.error}`
        );
        break;
      }

      case 'startWildFlyDebug': {
        const snap = await getTcpPortsSnapshot();
        const running = snap.listening.has(env.managementPort) || snap.listening.has(env.httpPort);
        if (running) {
          if (snap.establishedLocal.has(env.debugPort)) {
            this.postToast('ok', `WildFly rodando e debugger já conectado na porta ${env.debugPort}!`);
          } else if (snap.listening.has(env.debugPort)) {
            await this.attachDebugger(env, true);
          } else {
            this.postToast('warn', 'WildFly já está rodando SEM debug 8787. Clique em Reiniciar para subir com debug!');
          }
          return;
        }
        // Antes de subir o WildFly parado, se SICA-commons estiver desatualizado, remonta o JAR automaticamente!
        if (isCommonsJarOutdated(env)) {
          this.postToast('info', 'SICA-commons alterado — atualizando lib\\SICA-commons.jar antes de subir...');
          await syncCommonsBeforeStart(env);
          this.needsRedeployReason = '';
        }
        if (env.folder) {
          // Usa "SICA: desenvolver" se existir no launch.json (sobe WildFly + auto-sync + debug), senão usa "WildFly: iniciar + debug (8787)"
          let cfgName = 'WildFly: iniciar + debug (8787)';
          try {
            const launchPath = path.join(env.wsRoot, '.vscode', 'launch.json');
            if (fs.existsSync(launchPath) && fs.readFileSync(launchPath, 'utf8').includes('"SICA: desenvolver"')) {
              cfgName = 'SICA: desenvolver';
            }
          } catch {}
          const ok = await vscode.debug.startDebugging(env.folder, cfgName);
          if (!ok) {
            startWildFlyInTerminal(env);
            this.postToast('info', 'WildFly iniciado no terminal com --debug 8787.');
          }
        } else {
          startWildFlyInTerminal(env);
        }
        break;
      }

      case 'attachDebugAutoSync': {
        await this.attachDebugger(env, true);
        break;
      }

      case 'startWildFlyOnly': {
        if (isCommonsJarOutdated(env)) {
          this.postToast('info', 'SICA-commons alterado — atualizando lib\\SICA-commons.jar antes de subir...');
          await syncCommonsBeforeStart(env);
          this.needsRedeployReason = '';
        }
        startWildFlyInTerminal(env);
        this.postToast('info', 'WildFly iniciando no terminal integrado (--debug 8787)...');
        break;
      }

      case 'restartWildFly': {
        this.postToast('info', 'Reiniciando WildFly com debug 8787...');
        await stopWildFlyGracefully(env);
        if (isCommonsJarOutdated(env)) {
          this.postToast('info', 'Atualizando lib\\SICA-commons.jar antes de subir...');
          await syncCommonsBeforeStart(env);
          this.needsRedeployReason = '';
        }
        startWildFlyInTerminal(env);
        this.postToast('ok', 'WildFly reiniciando no terminal integrado!');
        await this.pushState();
        break;
      }

      case 'stopWildFly': {
        this.postToast('info', 'Parando WildFly...');
        const stopped = await stopWildFlyGracefully(env);
        this.postToast(
          stopped ? 'ok' : 'err',
          stopped ? 'WildFly parado com sucesso.' : 'Não foi possível confirmar a parada do WildFly.'
        );
        await this.pushState();
        break;
      }

      case 'testSicaDS': {
        const up = await checkPortListening(env.managementPort);
        if (!up) {
          this.postToast('err', 'Inicie o WildFly primeiro para testar o SicaDS.');
          return;
        }
        this.postToast('info', 'Testando pool java:/SicaDS...');
        const res = await runJbossCli(env, '/subsystem=datasources/data-source=SicaDS:test-connection-in-pool');
        const ok = res.ok && res.stdout.includes('"success"');
        this.postToast(
          ok ? 'ok' : 'err',
          ok ? 'SicaDS conectado com sucesso!' : `Falha no SicaDS: ${(res.stderr || res.stdout || 'verifique VPN/credenciais').slice(0, 140)}`
        );
        break;
      }

      case 'tailLog': {
        const logPath = env.wildFlyPath ? path.join(env.wildFlyPath, 'standalone', 'log', 'server.log') : '';
        if (!logPath || !fs.existsSync(logPath)) {
          this.postToast('err', 'server.log ainda não existe. Inicie o WildFly primeiro.');
          return;
        }
        const existing = findExistingTerminal('WildFly: server.log');
        if (existing) {
          existing.show(false);
          return;
        }
        const t = vscode.window.createTerminal({ name: 'WildFly: server.log' });
        t.show(false);
        t.sendText(`powershell.exe -NoProfile -Command "Get-Content '${logPath}' -Tail 200 -Wait"`, true);
        break;
      }

      case 'cleanServer': {
        const up = (await checkPortListening(env.managementPort)) || (await checkPortListening(env.httpPort));
        if (up) {
          this.postToast('err', 'Pare o WildFly antes de limpar o servidor.');
          return;
        }
        const ans = await vscode.window.showWarningMessage(
          'Apagar deployments, log, tmp, timer-service-data e wsdl do WildFly? (standalone.xml e módulos são preservados)',
          { modal: true },
          'Sim, limpar'
        );
        if (ans !== 'Sim, limpar') return;

        const script = path.join(env.wsRoot, '.vscode', 'scripts', 'wildfly-limpar.ps1');
        if (fs.existsSync(script)) {
          const term = getOrCreateTerminal('WildFly: Limpar', {});
          term.show(false);
          term.sendText(
            `powershell.exe -NoProfile -ExecutionPolicy Bypass -File "${script}" -JbossHome "${env.wildFlyPath}" -Confirmacao Sim`,
            true
          );
          this.postToast('ok', 'Limpeza iniciada no terminal.');
        } else {
          await runTaskReliable(env, 'WildFly: limpar servidor');
        }
        break;
      }

      // ===== BUILD, ECJ, DEPLOY, SYNC, PROJETO MAVEN =====

      case 'recompilarEcj':
        await recompileEcjDirect((k, t) => this.postToast(k, t));
        break;

      case 'updateMavenProject':
        await updateMavenProject(env, (k, t) => this.postToast(k, t));
        break;

      case 'cleanJavaWorkspace':
        await cleanJavaWorkspace((k, t) => this.postToast(k, t));
        break;

      case 'buildMaven':
        await runTaskReliable(env, 'SICA: build (mvn clean install)', () => {
          const mvnExe = env.mavenPath && fs.existsSync(path.join(env.mavenPath, 'bin', 'mvn.cmd'))
            ? `"${path.join(env.mavenPath, 'bin', 'mvn.cmd')}"`
            : 'mvn';
          const termEnv = env.javaHome ? { JAVA_HOME: env.javaHome } : undefined;
          const t = getOrCreateTerminal('SICA: Build Maven', {
            shellPath: 'cmd.exe',
            cwd: env.sicaWebDir || env.wsRoot,
            env: termEnv
          });
          t.show(false);
          t.sendText(`${mvnExe} -B clean install -DskipTests`, true);
        });
        break;

      case 'deployExploded':
        this.needsRedeployReason = '';
        await runTaskReliable(env, 'SICA: deploy (exploded)', () => this.runDeployScript(env, 'Completo'));
        break;

      case 'buildAndDeploy':
        this.needsRedeployReason = '';
        await runTaskReliable(env, 'SICA: build + deploy', () => {
          const mvnExe = env.mavenPath && fs.existsSync(path.join(env.mavenPath, 'bin', 'mvn.cmd'))
            ? `"${path.join(env.mavenPath, 'bin', 'mvn.cmd')}"`
            : 'mvn';
          const script = path.join(env.wsRoot, '.vscode', 'scripts', 'sica-deploy.ps1');
          const depDir = path.join(env.wildFlyPath, 'standalone', 'deployments');
          const termEnv = env.javaHome ? { JAVA_HOME: env.javaHome } : undefined;
          const t = getOrCreateTerminal('SICA: Build + Deploy', {
            shellPath: 'cmd.exe',
            cwd: env.sicaWebDir || env.wsRoot,
            env: termEnv
          });
          t.show(false);
          if (fs.existsSync(script)) {
            t.sendText(
              `${mvnExe} -B clean install -DskipTests && powershell.exe -NoProfile -ExecutionPolicy Bypass -File "${script}" -Modo Completo -SicaWebDir "${env.sicaWebDir}" -Deployments "${depDir}"`,
              true
            );
          } else {
            t.sendText(`${mvnExe} -B clean install -DskipTests`, true);
          }
        });
        break;

      case 'redeployRapido':
        this.needsRedeployReason = '';
        await runTaskReliable(env, 'SICA: redeploy rápido (sem Maven)', () => this.runDeployScript(env, 'Redeploy'));
        await this.pushState();
        break;

      case 'autoSync': {
        this.autoSyncEnabled = !this.autoSyncEnabled;
        this.postToast(
          this.autoSyncEnabled ? 'ok' : 'warn',
          this.autoSyncEnabled
            ? 'Auto-Sync ao salvar ATIVADO! Todo Ctrl+S em .xhtml/.js/.css/.java já atualiza o WildFly.'
            : 'Auto-Sync ao salvar pausado.'
        );
        await this.pushState();
        break;
      }

      case 'syncNow': {
        this.runDeployScript(env, 'Sync');
        this.postToast('ok', 'Sincronização completa (webapp + classes) iniciada!');
        break;
      }

      case 'metamodelo':
        await runTaskReliable(env, 'SICA: gerar metamodelo JPA (SICA-commons)', () => {
          const script = path.join(env.wsRoot, '.vscode', 'scripts', 'sica-metamodelo.ps1');
          const t = getOrCreateTerminal('SICA: Metamodelo JPA', { env: { JAVA_HOME: env.javaHome } });
          t.show(false);
          t.sendText(`powershell.exe -NoProfile -ExecutionPolicy Bypass -File "${script}"`, true);
        });
        break;

      case 'openBrowser':
        vscode.env.openExternal(vscode.Uri.parse(`http://localhost:${env.httpPort}/`));
        break;
    }
  }

  runDeployScript(env, modo) {
    const script = path.join(env.wsRoot, '.vscode', 'scripts', 'sica-deploy.ps1');
    if (!fs.existsSync(script)) {
      this.postToast('err', 'Script .vscode/scripts/sica-deploy.ps1 não encontrado.');
      return;
    }
    const depDir = path.join(env.wildFlyPath, 'standalone', 'deployments');
    const termEnv = env.javaHome ? { JAVA_HOME: env.javaHome } : undefined;
    const t = getOrCreateTerminal(`SICA: Deploy (${modo})`, { cwd: env.wsRoot, env: termEnv });
    t.show(false);
    t.sendText(
      `powershell.exe -NoProfile -ExecutionPolicy Bypass -File "${script}" -Modo ${modo} -SicaWebDir "${env.sicaWebDir}" -Deployments "${depDir}"`,
      true
    );
  }

  async attachDebugger(env, withAutoSync) {
    const snap = await getTcpPortsSnapshot();
    const dbgOpen = snap.listening.has(env.debugPort);
    const dbgAlreadyAttached = snap.establishedLocal.has(env.debugPort);
    if (dbgAlreadyAttached) {
      this.postToast('ok', `Debugger já está conectado na porta ${env.debugPort}!`);
      return;
    }
    if (!dbgOpen) {
      this.postToast('err', `Porta debug ${env.debugPort} não está aberta. Inicie ou reinicie o WildFly com Debug (8787)!`);
      return;
    }
    if (env.folder) {
      // Com Auto-Sync nativo da extensão ativo, anexa direto no debugger sem abrir terminal PowerShell duplicado!
      const cfgName = withAutoSync && !this.autoSyncEnabled
        ? 'WildFly: anexar debug + auto-sync'
        : 'WildFly: anexar debug (servidor já iniciado)';
      const ok = await vscode.debug.startDebugging(env.folder, cfgName);
      if (!ok) {
        await vscode.debug.startDebugging(env.folder, {
          type: 'java',
          name: 'WildFly Debug (8787)',
          request: 'attach',
          hostName: 'localhost',
          port: env.debugPort
        });
      }
      this.postToast('ok', `Debugger anexado na porta ${env.debugPort} + Auto-Sync ativo!`);
    }
  }
}

// ==================== ACTIVATE ====================

function activate(context) {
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
      await provider.handleMessage({ type: 'startWildFlyDebug' });
    }),
    vscode.commands.registerCommand('sicaPanel.stopWildFly', async () => {
      await provider.handleMessage({ type: 'stopWildFly' });
    }),
    vscode.commands.registerCommand('sicaPanel.updateMavenProject', async () => {
      await updateMavenProject(resolveEnv(), (k, t) => provider.postToast(k, t));
    }),
    vscode.commands.registerCommand('sicaPanel.cleanJavaWorkspace', async () => {
      await cleanJavaWorkspace((k, t) => provider.postToast(k, t));
    }),
    vscode.commands.registerCommand('sicaPanel.switchDatabase', async () => {
      const env = resolveEnv();
      const profiles = loadProfiles();
      if (profiles.length === 0) {
        vscode.commands.executeCommand('workbench.view.extension.sica-panel-container');
        vscode.window.showInformationMessage('Nenhum perfil salvo ainda — abra o Painel SICA > Banco de Dados > Configurar.');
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

  provider.pushState();
  const pollTimer = setInterval(() => provider.pushState(), 4000);
  context.subscriptions.push({ dispose: () => clearInterval(pollTimer) });

  // ==================== AUTO-SYNC NATIVO AO SALVAR (Ctrl+S) ====================
  // 1) Copia imediatamente .xhtml / .js / .css / resources ao salvar no VS Code (< 5ms, sem terminal extra)
  const saveListener = vscode.workspace.onDidSaveTextDocument((doc) => {
    if (!provider.autoSyncEnabled) return;
    try {
      const env = resolveEnv();
      const syncedRel = syncSingleSourceFile(doc.uri.fsPath, env);
      if (syncedRel) {
        const shortName = path.basename(syncedRel);
        provider.lastSyncInfo = `${shortName} (${formatNowTime()})`;
        vscode.window.setStatusBarMessage(`$(check) SICA Sync: ${syncedRel}`, 3500);
        provider.post({
          type: 'syncPulse',
          file: shortName,
          info: provider.lastSyncInfo
        });
      }
    } catch (err) {
      vscode.window.setStatusBarMessage(`$(warning) SICA Sync erro: ${err.message}`, 5000);
    }
  });
  context.subscriptions.push(saveListener);

  // 2) Observa classes .class recompiladas pelo ECJ do VS Code (SICA-web / SICA-ejb / SICA-commons) com debounce
  const pendingClasses = new Set();
  let classDebounce = null;
  const flushPendingClasses = () => {
    classDebounce = null;
    if (!provider.autoSyncEnabled) {
      pendingClasses.clear();
      return;
    }
    const batch = Array.from(pendingClasses);
    pendingClasses.clear();
    // Ignora lotes enormes (> 300 classes) de um mvn clean install completo
    if (batch.length === 0 || batch.length > 300) return;

    try {
      const env = resolveEnv();
      let copied = 0;
      const newClasses = [];
      const commonsClasses = [];

      for (const f of batch) {
        try {
          const res = syncSingleClassFile(f, env);
          if (res.copied) copied++;
          if (res.isNew && res.shortName) newClasses.push(res.shortName);
          if (res.isCommons && res.shortName) commonsClasses.push(res.shortName);
        } catch {}
      }

      if (copied > 0) {
        provider.lastSyncInfo = `${copied} classe(s) (${formatNowTime()})`;
        vscode.window.setStatusBarMessage(`$(check) SICA Sync: ${copied} classe(s) atualizada(s) no deploy`, 3500);
        provider.post({
          type: 'syncPulse',
          file: `${copied} classe(s)`,
          info: provider.lastSyncInfo
        });
      }

      if (commonsClasses.length > 0 || newClasses.length > 0) {
        const reason = commonsClasses.length > 0
          ? `SICA-commons alterado (${commonsClasses.slice(0, 2).join(', ')})`
          : `Classe nova (${newClasses.slice(0, 2).join(', ')})`;
        provider.needsRedeployReason = reason;
        provider.pushState();

        // Oferece 1-clique para Redeploy Rápido (sem spamar: no máximo 1 aviso a cada 20s)
        const now = Date.now();
        if (now - provider.lastRedeployPromptAt > 20000) {
          provider.lastRedeployPromptAt = now;
          vscode.window
            .showInformationMessage(
              `SICA: ${reason} — faça "Redeploy Rápido" (sem Maven) para o WildFly carregar a classe/JAR.`,
              'Redeploy Rápido agora'
            )
            .then((choice) => {
              if (choice === 'Redeploy Rápido agora') {
                provider.handleMessage({ type: 'redeployRapido' });
              }
            });
        }
      }
    } catch {}
  };

  const queueClassFile = (uri) => {
    if (!provider.autoSyncEnabled) return;
    pendingClasses.add(uri.fsPath);
    if (classDebounce) clearTimeout(classDebounce);
    classDebounce = setTimeout(flushPendingClasses, 500);
  };

  const classWatcher = vscode.workspace.createFileSystemWatcher('**/SICA-{web,ejb,commons}/target/classes/**/*.class');
  classWatcher.onDidChange(queueClassFile);
  classWatcher.onDidCreate(queueClassFile);
  context.subscriptions.push(classWatcher);

  // Ponte de comandos do SicaLauncher.exe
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
