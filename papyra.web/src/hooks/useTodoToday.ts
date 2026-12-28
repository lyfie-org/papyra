import { useQuery } from '@tanstack/react-query';
import { todayIn, type Day } from '../lib/journalDay';

interface TodoTodayAnswer {
  today: Day;
}

export function useTodoToday(enabled = true): Day {
  const { data } = useQuery<TodoTodayAnswer>({
    queryKey: ['todos', 'today'],
    enabled,
    queryFn: async () => {
      const res = await fetch('/api/todos/due?limit=1');
      if (!res.ok) throw new Error(String(res.status));
      return (await res.json()) as TodoTodayAnswer;
    },
    staleTime: 60_000,
    refetchInterval: 5 * 60_000,
    retry: 1,
  });
  return data?.today ?? todayIn(new Date(), undefined);
}
