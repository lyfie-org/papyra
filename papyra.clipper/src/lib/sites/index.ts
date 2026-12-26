import type { Site } from '../types.ts'
import { chats } from './chat.ts'
import { github, hackerNews, stackExchange } from './forums.ts'
import { gdocs } from './gdocs.ts'
import { twitter, youtube } from './media.ts'
import { reddit } from './reddit.ts'

export const SITES: Site[] = [...chats, gdocs, reddit, github, stackExchange, hackerNews, youtube, twitter]
