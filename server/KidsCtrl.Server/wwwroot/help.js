// The help texts of the parent page's "?" buttons. app.js draws them (helpButton); this file holds only the words.
//
// One entry per topic:
//   title   the heading of the help dialog
//   intro   paragraphs at the top
//   points  a list of the choices or parts, each "Name: what it does" (optional)
//   steps   numbered steps (optional)
//   notes   small paragraphs at the end (optional)
//   more    the path of an article on the help site, support.kidsctrl.com (optional)
// A link is [the words](https://the address). It opens in a new tab.
//
// To add help: add a topic here, then put helpButton("topicName") next to the setting in app.js. A card gets its "?"
// from cardTitle("Its title", "topicName").

const HELP = {
  // ---- Settings: one topic for each card ----

  serverName: {
    title: "This server's name",
    intro: [
      "Your PCs reach this server at an address. Give the server a name, and the PCs use the name instead of an IP address. Then the PCs still find the server when its IP address changes.",
    ],
    points: [
      "A name, for example kidsctrl.home: the PCs use the name with this server's port.",
      "A name and a port, for example kids.example.com:443: the PCs use that port. Use this when a router or a proxy forwards another port to the server.",
      "Empty: each PC keeps the address that it was paired with.",
    ],
    notes: [
      "The name must lead to this server from the child's PC, through your router's DNS or a public DNS name.",
      "Each PC tries the name first. A PC that cannot reach the server at the name keeps its old address, and its page says why.",
      "Add a PC shows this name.",
    ],
  },

  timeZone: {
    title: "Family time zone",
    more: "/problems/locked-early",
    intro: [
      "The time zone that your family lives in. Downtime follows it, and the AI helper uses it for the date and time.",
    ],
    points: [
      "A PC with the same time zone: nothing to do.",
      "A PC with a different time zone: the PC's page shows a warning with Fix time zone!. Press it, and KidsCtrl sets Windows on that PC to the family time zone.",
    ],
    notes: [
      "KidsCtrl never changes a PC's time zone by itself. The server's clock can use a different time zone.",
    ],
  },

  pcSettings: {
    title: "Your PCs' settings",
    intro: [
      "You chose this once, when you set up KidsCtrl. It decides where you set the rules.",
    ],
    points: [
      "One set for all PCs: you set the programs, rules, websites, YouTube and the downtime schedule once, under House rules. Every PC uses them.",
      "Each PC its own: every PC has its own programs, rules, websites, YouTube and downtime schedule, on the PC's page.",
    ],
    notes: [
      "With both choices, each PC has its own PC settings tab, child accounts, locks, activity and requests. The unlock password is the same on all PCs.",
      "This choice cannot be changed later.",
    ],
  },

  certificate: {
    title: "HTTPS certificate",
    more: "/get-started/free-version",
    intro: [
      "The parent page and the PCs talk to this server over HTTPS. Each PC remembers the server's key when you pair it, so no other computer can act as the server.",
    ],
    points: [
      "This server's own certificate (the default): the server makes it. Your paired PCs trust it. A browser shows a warning until you trust it on that computer (Settings › Notifications shows how).",
      "A pasted certificate: for a proxy that checks certificates, such as Cloudflare Tunnel. For Cloudflare, make an Origin CA certificate for this server's name (SSL/TLS › Origin Server › Create Certificate). Paste it and its private key here.",
      "A certificate from the command line (--cert and --key): the server always uses it. This card then only shows it.",
    ],
    notes: [
      "If the server's key changes, you must pair again the PCs that were paired directly with this server (not through Cloudflare). KidsCtrl asks before it saves.",
      "A pasted certificate replaces the server's own certificate, and the server deletes its own. Remove goes back to a new certificate of the server's own.",
      "KidsCtrl warns you 30 days before a pasted certificate runs out.",
    ],
  },

  websiteCategories: {
    title: "Website categories",
    more: "/apps-websites/block-websites",
    intro: [
      "Cloudflare sorts websites into categories, for example Education, Gaming, Social Networks and Adult Themes. With categories, you block or allow a whole group of websites at once, instead of one website at a time.",
    ],
    steps: [
      "Set up a free Cloudflare account and an API token. The ? next to API token shows how.",
      "Paste the token here and press Check and turn on. KidsCtrl then sets up Cloudflare Gateway for each PC.",
      "Choose the categories under House rules › Websites, or on a PC's Websites tab.",
    ],
    points: [
      "Allow all websites, except the ones I block: you choose the categories to block.",
      "Block all websites, except the ones I allow: you choose the categories to allow.",
      "Always blocked: categories that are blocked with both choices. KidsCtrl starts with security threats, adult content, gambling and a few more.",
    ],
    notes: [
      "Your website lists come first: a website on a list is allowed or blocked by the list, whatever its category.",
      "Web activity also shows each website's category.",
      "If Cloudflare refuses the token, the categories cannot change until you save a token that works. The PCs keep the categories that they have.",
      "Turn off removes KidsCtrl's setup at Cloudflare. Your website lists keep working.",
    ],
  },

  account: {
    title: "Your account",
    more: "/account/forgot-password",
    intro: [
      "The parent account that signs in to this page.",
    ],
    points: [
      "Email: you sign in with it. To change it, type the new one, click Save email, and type your password. In order for Apple and Google notifications to work, this must be a real email address.", 
      "Change password: type your current password, then the new one (at least 8 characters). You stay signed in here. Every other browser must sign in again.",
      "Forgot your password: If you have email sending configured, click Reset password on the sign-in page. Otherwise on the server CLI run: kidsctrl-server set-password.",
      "Two-step sign-in: click Turn on…, scan the QR code with an authenticator app, and type the code it shows and your password. From then on, you sign in with your password and the app's 6-digit code. Reset password asks for the code too. Every other browser must sign in again.",
      "Lost the phone with the app: on the server CLI run: kidsctrl-server mfa-off --email <your email>.",
    ],
  },

  parents: {
    title: "Parents",
    more: "/account/forgot-password",
    intro: [
      "Everyone who can login and manager this server. You can add or remove parents. Each parent has the same rights.",
    ],
    points: [
      "Invite: type the other parent's email and click Invite. KidsCtrl emails them a link to choose a password. The link works for 7 days. Send again sends a new link.",
      "Remove: that parent can't sign in any more, and their browsers stop getting notifications. You can't remove yourself. Another parent can.",
      "If the server can't send email, add a user on the CLI: kidsctrl-server set-password --email <their email> --password <a password>.",
    ],
  },

  notifications: {
    title: "Notifications",
    more: "/notifications/phone-app",
    intro: [
      "KidsCtrl tells you when a child asks for something (more time, a program, a website, an unlock), when a new program shows up, and when there is a problem. All of it appears under the bell in the top bar.",
    ],
    points: [
      "Browser notifications: also show each one as a notification from your browser. While a KidsCtrl tab is open, every browser can show them.",
      "Turn on in this browser: get them also when KidsCtrl is closed, and on a phone. Do this once in each browser. In Chrome and Edge, a notification has Allow and Say no buttons.",
      "Send a test notification: sends one to every browser in the list, to show that it works.",
    ],
    notes: [
      "For notifications while KidsCtrl is closed, the browser must trust this server's certificate. The part at the bottom of the card shows how.",
      "On an iPhone or iPad, add KidsCtrl to the Home Screen first (Share › Add to Home Screen).",
      "Notifications while KidsCtrl is closed need your email under Your account.",
    ],
  },

  downloads: {
    title: "Downloads",
    more: "/get-started/install-on-a-pc",
    intro: [
      "The files that a child's PC needs, from this server. Open the address on the child's PC and download them there. That page needs no sign-in.",
    ],
    points: [
      "KidsCtrl for the child's PC: the setup program. Run it as an administrator, with a pairing code from Add a PC.",
      "KidsCtrl YouTube extension for Firefox: KidsCtrl installs it in Firefox by itself. Download it only to install it by hand.",
    ],
    notes: [
      "KidsCtrl on each PC updates itself to the version of this server. You do not need to download anything.",
    ],
  },

  clientUpdates: {
    title: "KidsCtrl updates",
    more: "/account/updates",
    intro: [
      "When you update this server, KidsCtrl on each PC updates itself to the same version. It is on by default.",
    ],
    points: [
      "When: the server looks at each PC every 15 minutes. A PC with an older KidsCtrl updates when nobody used it for 15 minutes, or at downtime. Nobody used it means no keyboard or mouse, no video and no full-screen program, in any account.",
      "What the child sees: KidsCtrl restarts for a moment. Firefox restarts if the YouTube extension changed.",
      "Safety: the PC installs only the setup from this server's downloads, and only if KidsCtrl's publisher signed it. A PC never goes back to an older version.",
      "Off: no PC updates by itself. Updates that a PC did not start yet are cancelled. You can still press Update client on a PC's page.",
    ],
    notes: [
      "If an update fails, the PC tells you, and the server tries again the next day. The PC's debugging log and the server log show each step.",
      "KidsCtrl 0.33 and older updates by itself only at downtime. Press Update client once to bring it to the current version.",
    ],
  },

  aiChat: {
    title: "AI",
    intro: [
      "An AI helper for your children, from OpenRouter. It opens in Firefox from the AI-Chat icon on each PC's desktop and taskbar. You can read every chat under AI chats, also the chats that a child removed.",
    ],
    points: [
      "Turn on AI features: the switch for every AI feature: AI-Chat, the Code Lab, voice typing, pictures, and sending AI websites to AI-Chat. Off turns all of them off on every PC, also AI features that KidsCtrl adds later. Your key and settings are kept.",
      "OpenRouter API key: the AI features need one. OpenRouter charges for each message and each picture. The ? next to the key shows how to get one.",
      "Chat model: the AI model that answers. The list shows the price of each model.",
      "Instructions for the AI: sent with every chat. The default tutors instead of doing homework and avoids adult topics.",
      "Pictures: the image model and its settings, used when a child asks for a picture.",
      "AI websites: sends AI chatbots in Firefox, such as ChatGPT, to AI-Chat, where you can read the chats.",
      "Use AI to categorize programs: the AI sorts each app on the Programs list into a kind, such as Games & Game Platforms, and adds a sentence about it and its website. Then you can put the app in the time limit of that kind with one click. It looks up one installed app a minute, and a new app a few minutes after it is installed.",
      "Code Lab server: the machine that runs your children's Python programs from the Code Lab. Online: it answered KidsCtrl's last check, which happens every 5 minutes. Offline: it did not answer, or it is not set up. The server log says why.",
    ],
    notes: [
      "To categorize an app, KidsCtrl sends its name, folder, file details and signature to OpenRouter. It never sends your children's account names.",
      "To control costs, set a credit limit on your key at OpenRouter that resets every month.",
    ],
  },

  serverLog: {
    title: "Server log",
    more: "/problems/report-a-problem",
    intro: [
      "What the server did since it started: its last lines, newest at the bottom. Use it to find out why something did not work.",
    ],
    points: [
      "Debug: everything, also each web request. The log fills fast.",
      "Info (the default): what the server does, with its warnings and errors.",
      "Warnings and errors: only what went wrong or looks wrong.",
      "Errors only: only what went wrong.",
    ],
    notes: [
      "A new level works at once and stays after a restart. The server's console and its --log file keep every line.",
    ],
  },

  about: {
    title: "About this server",
    more: "/problems/report-a-problem",
    intro: [
      "Facts about this server, for when you need help or move the server to another computer.",
    ],
    points: [
      "Version: the KidsCtrl version on this server, and when it was built.",
      "HTTPS key: the fingerprint of the server's key. Each PC remembers the key when you pair it.",
      "Certificate: the server's own certificate, or one from a certificate authority.",
      "Data folder: where the server keeps everything: settings, rules, activity, chats and keys. To keep them, back up this folder.",
    ],
  },

  yourPcs: {
    title: "Your PCs",
    more: "/get-started/install-on-a-pc",
    intro: [
      "Each PC that KidsCtrl looks after. A green dot means that the PC checked in during the last 30 minutes.",
    ],
    points: [
      "Add a PC: gives you a code. Type it in KidsCtrl's setup on the child's PC.",
      "Children: the Windows accounts on that PC that the rules apply to. A standard account protects best, because a child with an administrator account can stop KidsCtrl.",
      "Turn off KidsCtrl: nothing is blocked on that PC until you turn it back on, or for a time you choose. Screen time and activity are still recorded.",
      "Remove: KidsCtrl forgets the PC. The PC keeps its last rules until you add it again.",
    ],
  },

  unlockPassword: {
    title: "Unlock password",
    more: "/screen-time/unlock-password",
    intro: [
      "A password for parents, typed on a child's PC. It is the same on all your PCs. Pick one that your children do not know.",
    ],
    points: [
      "On the downtime screen: unlock the PC for a while.",
      "On the card of a blocked program: Temporarily allow, to let the program run.",
      "When time is up: add more time.",
      "In the menu of the KidsCtrl icon: Disable, to turn KidsCtrl off on that PC for a while, and Delay next downtime.",
    ],
    notes: [
      "After five wrong tries, the PC waits 1 minute before the next try, and longer after each new wrong try (up to 30 minutes).",
      "Without a password, nobody can unlock a PC on the PC itself. You can still do it from this page.",
    ],
  },

  // ---- API keys ----

  openrouterKey: {
    title: "How to get an OpenRouter API key",
    intro: [
      "KidsCtrl's AI features use OpenRouter. OpenRouter charges a little for each message and each picture, from credit that you buy.",
    ],
    steps: [
      "Sign in at [openrouter.ai](https://openrouter.ai), or make an account. Then buy some credit.",
      "Open [openrouter.ai › Keys](https://openrouter.ai/settings/keys) and create a new key. Name it KidsCtrl.",
      "Give the key a credit limit that resets every month. Then it cannot spend more than that limit in 30 days.",
      "Copy the key. It starts with sk-or-v1-.",
      "Paste the key in the OpenRouter API key field, then press Check the key and turn on.",
    ],
    notes: [
      "KidsCtrl keeps the key on this server only and never shows it again.",
      "If OpenRouter stops accepting the key, the AI features turn off on every PC until you save a key that works.",
    ],
  },

  firefox: {
    title: "Firefox",
    more: "/apps-websites/other-browsers",
    intro: [
      "KidsCtrl manages Firefox. Website filtering, the YouTube settings and website activity work only in Firefox. On a PC without Firefox, children can visit any website in any browser.",
    ],
    points: [
      "Install Firefox: the PC downloads the newest Firefox from Mozilla and installs it for every account. This takes a few minutes. The PC installs it only if Mozilla signed the installer.",
      "After the install: Firefox is the default browser, and KidsCtrl blocks the other browsers for the children. You can change this under Websites › Browser settings.",
    ],
    notes: [
      "If the install fails, this card shows why. Press Try again to install it again.",
    ],
  },

  // ---- Websites page ----

  browsers: {
    title: "Browser settings",
    more: "/apps-websites/other-browsers",
    intro: [
      "These settings apply to the web browsers on the PC. Website filtering, the YouTube settings and website activity work only in Firefox, so KidsCtrl recommends Firefox only.",
    ],
    points: [
      "Block non-Firefox browsers: KidsCtrl closes every other web browser when a child opens it, for example Chrome, Edge, Brave and Opera. The child sees a message that says to use Firefox. Firefox is also the default browser, so links open in Firefox. Microsoft Edge WebView2 stays allowed, because Windows and many apps need it.",
      "Turn off private / incognito windows: the browsers do not open private windows.",
      "Turn off the browsers' built-in DNS-over-HTTPS: the browsers do not use their own secure DNS servers.",
      "Turn off Firefox's Troubleshoot Mode: Troubleshoot Mode starts Firefox without the KidsCtrl extension, so without the website filter.",
    ],
    notes: [
      "Block non-Firefox browsers applies only on a PC with Firefox. On a PC without Firefox, the other browsers stay allowed, so the child always has a browser. Settings shows which PCs have no Firefox.",
      "To allow one browser, for example Chrome, allow it on the Programs page. Your own rule wins over this setting.",
      "Firefox becomes the default browser at each account's next sign-in. Microsoft documents this for Windows Pro, Enterprise and Education, not for Windows Home. On Windows Home, if links still open in another browser, set Firefox as the default in each child's account: Settings › Apps › Default apps.",
    ],
  },

  cloudflareToken: {
    title: "How to get a Cloudflare API token",
    more: "/apps-websites/block-websites",
    intro: [
      "Website categories use Cloudflare Gateway. A family account is free.",
    ],
    steps: [
      "Sign up at [dash.cloudflare.com](https://dash.cloudflare.com/sign-up). Then open Zero Trust and choose the Free plan (pick any team name).",
      "Make an API token: My Profile › API Tokens › Create Token › Custom token.",
      "Permissions: Account · Zero Trust · Edit, and Account · Account Analytics · Read (for the categories in Web activity). Account resources: your account.",
      "Leave the TTL empty (no start or end date). Create the token and copy it.",
      "Paste it in the API token field under Settings › Website categories, then press Check and turn on.",
    ],
    notes: [
      "The account ID is only needed if the token can use several accounts (Account Home › the account's menu › Copy account ID).",
      "If Cloudflare stops accepting the token, the categories cannot change until you save a token that works. The PCs keep the categories they have.",
    ],
  },
};
// The Simple view shows nothing about certificates: its Notifications and About cards use these.
HELP.notificationsSimple = { ...HELP.notifications, notes: HELP.notifications.notes.filter((t) => !t.includes("certificate")) };
HELP.aboutSimple = { ...HELP.about, points: HELP.about.points.filter((t) => !/^(HTTPS key|Certificate):/.test(t)) };

