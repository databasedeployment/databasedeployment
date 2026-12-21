'use strict';

// User interface strings in English and Turkish. Every key exists in both languages.
// API identifiers, SQL, object names and server messages are never translated here.
const I18N = {
  en: {
    pageTitle: 'Schema Compare',
    close: 'Close',
    source: 'Source', target: 'Target', selectConnection: 'select connection',
    swap: 'Source ↔ Target', toggleLang: 'Language',
    pickTwo: 'Select two connections to compare.',
    pickTwoHint: 'Choose the source and the target with the buttons above.',
    pairReady: 'Source {source} and target {target} are selected.',
    connect: 'Connect', connectSource: 'Source connection', connectTarget: 'Target connection',
    recentConnections: 'Recent connections', none: 'None.',
    forgetConnection: 'Remove recent connection',
    pwSaved: ' · password saved', listUnreadable: 'Could not read the list.',
    connectionProperties: 'Connection properties', serverName: 'Server name', serverPh: 'server\\instance',
    authentication: 'Authentication', authWindows: 'Windows Authentication', authSql: 'SQL Server Authentication',
    username: 'Username', password: 'Password', rememberPassword: 'Remember password',
    database: 'Database', listFirst: '— enter server —', selectOpt: '— select —',
    encrypt: 'Encrypt', encOptional: 'Optional (False)', encMandatory: 'Mandatory (True)',
    trustCert: 'Trust server certificate', trustTrue: 'True', trustFalse: 'False',
    testConnection: 'Test connection', cancel: 'Cancel',
    storedPwHint: 'The saved password is resolved on the server. Leave the field empty.',
    enterServerFirst: 'Enter the server name first.', listingDatabases: 'listing databases…',
    couldNotList: 'Could not list the databases.', databasesFound: '{n} databases found.',
    testing: 'testing…', couldNotConnect: 'Could not connect.',
    connectedAs: 'Connected to {server} ({version}) as {login}',
    serverRequired: 'Server name is required.', databaseRequired: 'Select a database.',
    windowsAuthOnly: 'Windows Authentication is only available when SchemaDiff runs on Windows. Use SQL Server Authentication.',
  },
  tr: {
    pageTitle: 'Şema Karşılaştırma',
    close: 'Kapat',
    source: 'Kaynak', target: 'Hedef', selectConnection: 'bağlantı seçin',
    swap: 'Kaynak ↔ Hedef', toggleLang: 'Dil',
    pickTwo: 'Karşılaştırmak için iki bağlantı seçin.',
    pickTwoHint: 'Kaynağı ve hedefi yukarıdaki düğmelerle seçin.',
    pairReady: 'Kaynak {source} ve hedef {target} seçildi.',
    connect: 'Bağlan', connectSource: 'Kaynak bağlantısı', connectTarget: 'Hedef bağlantısı',
    recentConnections: 'Son bağlantılar', none: 'Kayıt yok.',
    forgetConnection: 'Son bağlantıyı kaldır',
    pwSaved: ' · parola kayıtlı', listUnreadable: 'Liste okunamadı.',
    connectionProperties: 'Bağlantı özellikleri', serverName: 'Sunucu adı', serverPh: 'sunucu\\örnek',
    authentication: 'Kimlik doğrulama', authWindows: 'Windows Kimlik Doğrulaması', authSql: 'SQL Server Kimlik Doğrulaması',
    username: 'Kullanıcı adı', password: 'Parola', rememberPassword: 'Parolayı hatırla',
    database: 'Veritabanı', listFirst: '— sunucu girin —', selectOpt: '— seçin —',
    encrypt: 'Şifreleme', encOptional: 'İsteğe bağlı (False)', encMandatory: 'Zorunlu (True)',
    trustCert: 'Sunucu sertifikasına güven', trustTrue: 'Evet', trustFalse: 'Hayır',
    testConnection: 'Bağlantıyı sına', cancel: 'İptal',
    storedPwHint: 'Kayıtlı parola sunucuda çözülür. Alanı boş bırakın.',
    enterServerFirst: 'Önce sunucu adını girin.', listingDatabases: 'veritabanları listeleniyor…',
    couldNotList: 'Veritabanları listelenemedi.', databasesFound: '{n} veritabanı bulundu.',
    testing: 'sınanıyor…', couldNotConnect: 'Bağlanılamadı.',
    connectedAs: '{server} ({version}) sunucusuna {login} olarak bağlanıldı',
    serverRequired: 'Sunucu adı zorunlu.', databaseRequired: 'Bir veritabanı seçin.',
    windowsAuthOnly: 'Windows Kimlik Doğrulaması yalnızca SchemaDiff Windows üzerinde çalışırken kullanılabilir. SQL Server Kimlik Doğrulaması kullanın.',
  },
};

// Messages the backend sends in English, mapped to their keys so they can be shown in Turkish too.
const SERVER_MESSAGES = {
  'Server name is required.': 'serverRequired',
  'Windows Authentication is only available when SchemaDiff runs on Windows. Use SQL Server Authentication.': 'windowsAuthOnly',
};

function translate(language, key, vars) {
  let text = I18N[language]?.[key] ?? I18N.en[key] ?? key;
  if (vars) for (const name in vars) text = text.replaceAll(`{${name}}`, vars[name]);
  return text;
}

function serverMessage(language, text) {
  const key = SERVER_MESSAGES[text];
  return key ? translate(language, key) : text;
}
