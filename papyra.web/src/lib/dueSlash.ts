import type { ExtensiveSlashCommand } from '@lyfie/luthor/presets/extensive';
import { addDays } from './journalDay';

export function createDueSlashCommand(today: string): ExtensiveSlashCommand {
  return {
    id: 'todo.due',
    label: 'Due date',
    description: 'End a to-do item with a due date',
    category: 'To-do',
    keywords: ['due', 'date', 'deadline', 'reminder', 'todo', 'to-do', 'task', 'remind'],
    action: ({ insertText }) => { insertText(` 📅 ${addDays(today, 1)}`); },
  };
}
