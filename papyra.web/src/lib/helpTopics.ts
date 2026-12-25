import type { MessageKey } from '../i18n/store';

export interface HelpTopic {
  title: MessageKey;
  what: MessageKey;
  steps: MessageKey[];
  docs?: string;
}

export const HELP_TOPICS: Record<string, HelpTopic> = {
  profile: { title: 'help.profile.title', what: 'help.profile.what', steps: ['help.profile.step1', 'help.profile.step2'], docs: 'accounts' },
  appearance: { title: 'help.appearance.title', what: 'help.appearance.what', steps: ['help.appearance.step1', 'help.appearance.step2'] },
  journal: { title: 'help.journal.title', what: 'help.journal.what', steps: ['help.journal.step1', 'help.journal.step2', 'help.journal.step3'], docs: 'journal' },
  notifications: { title: 'help.notifications.title', what: 'help.notifications.what', steps: ['help.notifications.step1', 'help.notifications.step2', 'help.notifications.step3'], docs: 'notifications' },
  security: { title: 'help.security.title', what: 'help.security.what', steps: ['help.security.step1', 'help.security.step2', 'help.security.step3'], docs: 'security' },
  data: { title: 'help.data.title', what: 'help.data.what', steps: ['help.data.step1', 'help.data.step2', 'help.data.step3'], docs: 'backups' },
  keys: { title: 'help.keys.title', what: 'help.keys.what', steps: ['help.keys.step1', 'help.keys.step2', 'help.keys.step3'], docs: 'accounts' },
  clipper: { title: 'help.clipper.title', what: 'help.clipper.what', steps: ['help.clipper.step1', 'help.clipper.step2', 'help.clipper.step3'], docs: 'clipper' },
  sync: { title: 'help.sync.title', what: 'help.sync.what', steps: ['help.sync.step1', 'help.sync.step2', 'help.sync.step3'], docs: 'backups' },
  users: { title: 'help.users.title', what: 'help.users.what', steps: ['help.users.step1', 'help.users.step2'], docs: 'accounts' },
  sso: { title: 'help.sso.title', what: 'help.sso.what', steps: ['help.sso.step1', 'help.sso.step2'], docs: 'accounts' },
  email: { title: 'help.email.title', what: 'help.email.what', steps: ['help.email.step1', 'help.email.step2'], docs: 'configuration' },
  channels: { title: 'help.channels.title', what: 'help.channels.what', steps: ['help.channels.step1', 'help.channels.step2', 'help.channels.step3'], docs: 'notifications' },
  voice: { title: 'help.voice.title', what: 'help.voice.what', steps: ['help.voice.step1', 'help.voice.step2', 'help.voice.step3'], docs: 'configuration' },
  instance: { title: 'help.instance.title', what: 'help.instance.what', steps: ['help.instance.step1', 'help.instance.step2', 'help.instance.step3'], docs: 'backups' },
  jobs: { title: 'help.jobs.title', what: 'help.jobs.what', steps: ['help.jobs.step1', 'help.jobs.step2'] },
  logs: { title: 'help.logs.title', what: 'help.logs.what', steps: ['help.logs.step1', 'help.logs.step2'], docs: 'troubleshooting' },
};
