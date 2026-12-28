import { useCallback, useEffect, useState } from 'react';
import type { LexicalEditor } from 'lexical';
import type { Voice } from '../hooks/useVoice';
import { useAuth } from '../hooks/useAuth';
import { embedRecording } from '../lib/editorVoice';
import { refreshMediaLimits } from '../lib/mediaLimits';
import DictationBar from './DictationBar';
import VoiceRecorder from './journal/VoiceRecorder';

export default function VoicePanel({ voice, editor, day, sealed, onClose }: {
  voice: Voice;
  editor: LexicalEditor | null;
  day: string;
  sealed?: boolean;
  onClose: () => void;
}) {
  const isAdmin = useAuth().user?.role === 'Admin';
  const [transcribes, setTranscribes] = useState(false);
  const [notWrittenOut, setNotWrittenOut] = useState(false);

  useEffect(() => {
    if (voice.kind !== 'record') return;
    let alive = true;
    void refreshMediaLimits().then((table) => {
      if (!alive) return;
      setTranscribes(!!table?.transcription && !sealed);
      setNotWrittenOut(!!table && !(table.writesOut ?? table.transcription));
    });
    return () => { alive = false; };
  }, [voice, sealed]);

  const add = useCallback(async (file: File) => {
    if (voice.kind !== 'record') return;
    if (voice.upload) await voice.upload(file);
    else if (editor) embedRecording(editor, file);
    else throw new Error('no editor');
  }, [voice, editor]);

  if (voice.kind === 'dictate') return <DictationBar key="dictate" editor={editor} canSetUp={isAdmin} onClose={onClose} />;
  return (
    <VoiceRecorder key="record" day={day} transcribe={transcribes} sealed={sealed} notWrittenOut={notWrittenOut} canSetUp={isAdmin}
      onFile={add} onClose={onClose} />
  );
}
