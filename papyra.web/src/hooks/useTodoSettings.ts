import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';

export interface TodoSettings {
  digestTime: string;
}

const KEY = ['todos', 'settings'] as const;

export function useTodoSettings() {
  return useQuery<TodoSettings>({
    queryKey: KEY,
    queryFn: async () => {
      const res = await fetch('/api/todos/settings');
      if (!res.ok) throw new Error(String(res.status));
      return (await res.json()) as TodoSettings;
    },
    staleTime: 60_000,
  });
}

export function useSaveTodoSettings() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: async (next: TodoSettings) => {
      const res = await fetch('/api/todos/settings', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(next),
      });
      if (!res.ok) throw new Error(String(res.status));
      return (await res.json()) as TodoSettings;
    },
    onSuccess: (saved) => queryClient.setQueryData(KEY, saved),
  });
}
